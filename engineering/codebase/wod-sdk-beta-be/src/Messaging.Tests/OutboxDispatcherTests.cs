using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using WoD.Sdk.Beta.Be.Messaging.Buses;
using WoD.Sdk.Beta.Be.Messaging.Reliability;
using WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;
using WoD.Sdk.Beta.Be.Messaging.Serialization.Serializers;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>The outbox dispatcher against a real Postgres: backoff, the park budget, poison parking, headers and trace, pruning, redrive, shutdown, the retrying execution strategy and the default locking claim.</summary>
public sealed class OutboxDispatcherTests(PostgresOutboxFixture fixture) : IClassFixture<PostgresOutboxFixture>, IAsyncLifetime, IDisposable
{
    private readonly ScriptedEventBus _bus = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly RecordingLoggerProvider _logs = new();

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose() => _logs.Dispose();

    [Fact]
    public async Task A_due_row_is_published_and_stamped()
    {
        await using var provider = BuildProvider();
        var id = (await SeedAsync(provider, 1))[0];

        (await DispatchAsync(provider)).Should().Be(1);

        var row = await ReadAsync(id);
        row.ProcessedOnUtc.Should().NotBeNull();
        row.Error.Should().BeNull();
        _bus.Published.Should().ContainSingle().Which.Should().Be(id.ToString("N")); // the bus stamps the row id as the message id
    }

    [Fact]
    public async Task A_failed_publish_backs_the_row_off_and_stops_the_batch()
    {
        await using var provider = BuildProvider();
        var ids = await SeedAsync(provider, 3);
        _bus.Down = true;

        (await DispatchAsync(provider)).Should().Be(0);

        var first = await ReadAsync(ids[0]);
        first.Attempts.Should().Be(1);
        first.ProcessedOnUtc.Should().BeNull();
        var backoff = first.NextAttemptOnUtc!.Value - _time.GetUtcNow();
        backoff.Should().BeGreaterThan(TimeSpan.FromSeconds(2.4)); // half to all of the 5s base delay
        backoff.Should().BeLessThan(TimeSpan.FromSeconds(5.1));
        _bus.Attempted.Should().Be(1); // the batch stopped at the first transport fault
        (await ReadAsync(ids[1])).Attempts.Should().Be(0);
        (await ReadAsync(ids[2])).Attempts.Should().Be(0);

        // The backed-off row is not claimed again until it is due, so a short outage does not burn its attempts.
        await DispatchAsync(provider);
        (await ReadAsync(ids[0])).Attempts.Should().Be(1);

        _time.Advance(TimeSpan.FromSeconds(30));
        _bus.Down = false;
        (await DispatchAsync(provider)).Should().Be(3);
        _bus.Published.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_row_at_the_attempt_cap_is_parked_until_it_is_redriven()
    {
        await using var provider = BuildProvider(o => { o.MaxDispatchAttempts = 2; o.MinAgeBeforePark = TimeSpan.Zero; });
        var id = (await SeedAsync(provider, 1))[0];
        _bus.Down = true;

        await DispatchAsync(provider);
        _time.Advance(TimeSpan.FromSeconds(30));
        await DispatchAsync(provider);

        var parked = await ReadAsync(id);
        parked.ProcessedOnUtc.Should().NotBeNull();
        parked.Error.Should().Be("broker down");
        parked.Attempts.Should().Be(2);

        _bus.Down = false;
        (await DispatchAsync(provider)).Should().Be(0); // parked rows are never claimed

        await using (var scope = provider.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<IOutboxRedrive>().RedriveAsync(null, CancellationToken.None)).Should().Be(1);

        (await DispatchAsync(provider)).Should().Be(1);
        var sent = await ReadAsync(id);
        sent.Error.Should().BeNull();
        sent.Attempts.Should().Be(0);
        sent.ProcessedOnUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task A_row_an_old_replica_cannot_resolve_stays_pending_until_a_replica_that_knows_the_type_publishes_it()
    {
        await using var oldReplica = BuildProvider(knowsTypes: false);
        await using var newReplica = BuildProvider();
        var id = (await SeedAsync(newReplica, 1))[0];

        (await DispatchAsync(oldReplica)).Should().Be(0);

        var waiting = await ReadAsync(id);
        waiting.ProcessedOnUtc.Should().BeNull(); // a rolling deploy must not park what the newer replica can send
        waiting.Attempts.Should().Be(1);
        waiting.Error.Should().Contain("Unresolved event type").And.Contain(typeof(PingEvent).FullName!);
        waiting.NextAttemptOnUtc.Should().BeAfter(_time.GetUtcNow());
        _bus.Published.Should().BeEmpty();
        _logs.Entries.Should().ContainSingle(entry => entry.EventId == 6202 && entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain(typeof(PingEvent).FullName!);

        // Backed off: the old replica does not claim the row again before it is due.
        await DispatchAsync(oldReplica);
        (await ReadAsync(id)).Attempts.Should().Be(1);

        _time.Advance(TimeSpan.FromSeconds(30));
        (await DispatchAsync(newReplica)).Should().Be(1);

        var sent = await ReadAsync(id);
        sent.ProcessedOnUtc.Should().NotBeNull();
        sent.Error.Should().BeNull();
        sent.NextAttemptOnUtc.Should().BeNull();
        _bus.Published.Should().ContainSingle().Which.Should().Be(id.ToString("N"));
    }

    [Fact]
    public async Task A_row_no_replica_resolves_is_parked_at_the_attempt_limit_without_blocking_the_batch()
    {
        await using var provider = BuildProvider(o => { o.MaxDispatchAttempts = 2; o.MinAgeBeforePark = TimeSpan.Zero; });
        var unknown = (await SeedAsync(provider, 1, type: "no.such.Type"))[0];
        var good = (await SeedAsync(provider, 1))[0];

        (await DispatchAsync(provider)).Should().Be(1); // the unknown row is retried later; the row behind it is sent now

        (await ReadAsync(unknown)).ProcessedOnUtc.Should().BeNull();
        (await ReadAsync(good)).ProcessedOnUtc.Should().NotBeNull();

        _time.Advance(TimeSpan.FromSeconds(30));
        await DispatchAsync(provider);

        var parked = await ReadAsync(unknown);
        parked.Attempts.Should().Be(2);
        parked.ProcessedOnUtc.Should().NotBeNull();
        parked.NextAttemptOnUtc.Should().BeNull();
        parked.Error.Should().Contain("Unresolved event type 'no.such.Type'");
    }

    [Fact]
    public async Task A_row_that_can_never_decode_is_parked_at_once_without_blocking_the_batch()
    {
        await using var provider = BuildProvider();
        var bad = (await SeedAsync(provider, 1, payload: [0xFF, 0x00, 0x7B]))[0];
        var good = (await SeedAsync(provider, 1))[0];

        (await DispatchAsync(provider)).Should().Be(1);

        var parked = await ReadAsync(bad);
        parked.Attempts.Should().Be(1);
        parked.ProcessedOnUtc.Should().NotBeNull();
        parked.Error.Should().NotBeNullOrEmpty();
        (await ReadAsync(good)).Error.Should().BeNull();
        (await ReadAsync(good)).ProcessedOnUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Stopping_mid_batch_keeps_the_stamps_of_rows_already_published()
    {
        await using var provider = BuildProvider();
        var ids = await SeedAsync(provider, 3);
        using var stopping = new CancellationTokenSource();
        _bus.OnPublish = () =>
        {
            stopping.Cancel(); // the host begins to stop while the first row is on the wire
            return Task.CompletedTask;
        };

        (await DispatchAsync(provider, cancellationToken: stopping.Token)).Should().Be(1);

        (await ReadAsync(ids[0])).ProcessedOnUtc.Should().NotBeNull();
        (await ReadAsync(ids[1])).ProcessedOnUtc.Should().BeNull();
        (await ReadAsync(ids[2])).Attempts.Should().Be(0);
    }

    [Fact]
    public async Task Dispatches_under_a_retrying_execution_strategy()
    {
        await using var provider = BuildProvider(retrying: true);
        await SeedAsync(provider, 2);

        (await DispatchAsync(provider)).Should().Be(2);
    }

    [Fact]
    public async Task A_row_at_the_attempt_cap_but_younger_than_the_park_window_keeps_retrying()
    {
        await using var provider = BuildProvider(o => o.MaxDispatchAttempts = 2); // MinAgeBeforePark stays at its 24h default
        var id = (await SeedAsync(provider, 1))[0];
        _bus.Down = true;

        for (var pass = 0; pass < 4; pass++)
        {
            await DispatchAsync(provider);
            _time.Advance(TimeSpan.FromMinutes(20)); // past the 15 min backoff cap, so the row is due again
        }

        var waiting = await ReadAsync(id);
        waiting.Attempts.Should().Be(4); // well past MaxDispatchAttempts
        waiting.ProcessedOnUtc.Should().BeNull();
        waiting.NextAttemptOnUtc.Should().NotBeNull();
        waiting.Error.Should().Be("broker down");

        _bus.Down = false;
        (await DispatchAsync(provider)).Should().Be(1); // the outage ended inside the window: nothing was parked
    }

    [Fact]
    public async Task A_row_at_the_attempt_cap_and_older_than_the_park_window_is_parked()
    {
        await using var provider = BuildProvider(o => o.MaxDispatchAttempts = 2);
        var id = (await SeedAsync(provider, 1, occurredOn: _time.GetUtcNow().AddHours(-25)))[0];
        _bus.Down = true;

        await DispatchAsync(provider);
        (await ReadAsync(id)).ProcessedOnUtc.Should().BeNull(); // one attempt of two
        _time.Advance(TimeSpan.FromSeconds(30));
        await DispatchAsync(provider);

        var parked = await ReadAsync(id);
        parked.Attempts.Should().Be(2);
        parked.ProcessedOnUtc.Should().NotBeNull();
        parked.Error.Should().Be("broker down");
    }

    [Fact]
    public async Task A_row_staged_in_another_content_type_is_parked_at_once_and_never_published()
    {
        await using var provider = BuildProvider();
        var id = (await SeedAsync(provider, 1, contentType: "application/xml"))[0];

        (await DispatchAsync(provider)).Should().Be(0);

        var parked = await ReadAsync(id);
        parked.ProcessedOnUtc.Should().NotBeNull();
        parked.Attempts.Should().Be(1);
        parked.Error.Should().Contain("application/xml").And.Contain("does not match");
        _bus.Attempted.Should().Be(0);
        _logs.Entries.Should().ContainSingle(entry => entry.EventId == 6204 && entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task The_staged_headers_become_the_publish_options_and_a_raw_reserved_header_is_dropped()
    {
        await using var provider = BuildProvider();
        var headers = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [MessageHeaderConstants.MessageId] = "caller-id-7",
            [MessageHeaderConstants.ReplyTo] = "replies",
            [MessageHeaderConstants.ConversationId] = "conversation-1",
            [MessageHeaderConstants.PartitionKey] = "tenant-9",
            [MessageHeaderConstants.EventType] = "forged.Type",
            ["tenant"] = "acme",
        });
        await SeedAsync(provider, 1, headersJson: headers);

        (await DispatchAsync(provider)).Should().Be(1);

        var options = _bus.Calls.Should().ContainSingle().Which.Options!;
        options.MessageId.Should().Be("caller-id-7");
        options.ReplyTo.Should().Be("replies");
        options.ConversationId.Should().Be("conversation-1");
        options.PartitionKey.Should().Be("tenant-9");
        options.Headers.Should().BeEquivalentTo(new Dictionary<string, string> { ["tenant"] = "acme" }); // the reserved keys never pass through raw
    }

    [Fact]
    public async Task The_publish_continues_the_trace_the_row_was_staged_in()
    {
        const string traceId = "0af7651916cd43dd8448eb211c80319c";
        const string spanId = "b7ad6b7169203331";
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == MessagingDiagnosticConstants.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        await using var provider = BuildProvider();
        var headers = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [MessageHeaderConstants.TraceParent] = $"00-{traceId}-{spanId}-01",
            [MessageHeaderConstants.TraceState] = "vendor=1",
        });
        await SeedAsync(provider, 1, headersJson: headers);

        (await DispatchAsync(provider)).Should().Be(1);

        var call = _bus.Calls.Should().ContainSingle().Which;
        call.TraceId.Should().Be(traceId); // the publish ran inside an activity of the producer's trace
        call.ParentSpanId.Should().Be(spanId);
        call.Options!.Headers.Should().Contain(MessageHeaderConstants.TraceParent, $"00-{traceId}-{spanId}-01"); // and the raw header still reaches the wire
    }

    [Fact]
    public async Task Pruning_deletes_old_processed_rows_and_keeps_recent_pending_and_parked_ones()
    {
        await using var provider = BuildProvider();
        var ids = await SeedAsync(provider, 4);
        var now = _time.GetUtcNow();
        await using (var context = fixture.NewContext())
        {
            var rows = await context.Set<OutboxMessageEntity>().ToDictionaryAsync(row => row.Id);
            rows[ids[0]].ProcessedOnUtc = now.AddDays(-10); // old and published: pruned
            rows[ids[1]].ProcessedOnUtc = now.AddDays(-1); // recent and published: kept
            rows[ids[2]].ProcessedOnUtc = now.AddDays(-10); // old but parked with its error: kept for redrive
            rows[ids[2]].Error = "poison";
            // ids[3] stays pending: kept
            await context.SaveChangesAsync();
        }

        await using var scope = provider.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IOutboxDispatcher>().PruneProcessedAsync(TimeSpan.FromDays(7), CancellationToken.None)).Should().Be(1);

        await using var verify = fixture.NewContext();
        (await verify.Set<OutboxMessageEntity>().Select(row => row.Id).ToListAsync()).Should().BeEquivalentTo([ids[1], ids[2], ids[3]]);
    }

    [Fact]
    public async Task A_transient_fault_while_saving_replays_the_unit_and_publishes_the_row_once_more_under_the_same_id()
    {
        var fault = new TransientFaultInterceptor(sql => sql.StartsWith("UPDATE", StringComparison.Ordinal) && sql.Contains("outbox_messages", StringComparison.Ordinal));
        await using var provider = BuildProvider(retrying: true, interceptor: fault);
        var id = (await SeedAsync(provider, 1))[0];

        (await DispatchAsync(provider)).Should().Be(1);

        fault.Fired.Should().Be(1);
        var row = await ReadAsync(id);
        row.ProcessedOnUtc.Should().NotBeNull();
        row.Error.Should().BeNull();
        _bus.Published.Should().Equal(id.ToString("N"), id.ToString("N")); // the first publish's stamp was lost with the failed save: at-least-once, one extra publish, one message id
        (await DispatchAsync(provider)).Should().Be(0);
        _bus.Published.Should().HaveCount(2); // the stamped row is not sent again
    }

    [Fact]
    public async Task Two_dispatchers_on_the_default_claim_publish_every_row_once()
    {
        await using var provider = BuildProvider(o => o.BatchSize = 7);
        var ids = await SeedAsync(provider, 120);
        _bus.OnPublish = () => Task.Delay(3); // widens the window in which an unlocked claim would be shared

        async Task DrainAsync()
        {
            while (await DispatchAsync(provider, batchSize: 7) > 0)
            {
            }
        }

        await Task.WhenAll(Task.Run(DrainAsync), Task.Run(DrainAsync));

        _bus.Published.Should().HaveCount(120);
        _bus.Published.Distinct().Should().HaveCount(120);
        _bus.Published.Should().BeEquivalentTo(ids.Select(id => id.ToString("N")));
    }

    [Fact]
    public async Task The_locking_claim_reads_schema_table_and_columns_from_the_model()
    {
        await fixture.ExecuteAsync(
            """
            CREATE SCHEMA IF NOT EXISTS msg;
            CREATE TABLE msg.outbox_messages (
                "Id" uuid PRIMARY KEY, "Type" text NOT NULL, "Payload" bytea NOT NULL, "ContentType" text NOT NULL,
                "OccurredOnUtc" timestamptz NOT NULL, "HeadersJson" text NOT NULL, "ProcessedOnUtc" timestamptz NULL,
                "Attempts" int NOT NULL, "NextAttemptOnUtc" timestamptz NULL, "Error" text NULL);
            """);
        var options = new DbContextOptionsBuilder<SchemaContext>().UseNpgsql(fixture.ConnectionString).Options;
        await using var context = new SchemaContext(options);
        context.Set<OutboxMessageEntity>().Add(new OutboxMessageEntity { Id = Guid.NewGuid(), Type = "t", Payload = [1], OccurredOnUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();

        await using var claim = await new PostgresSkipLockedOutboxClaimRepository().ClaimPendingAsync(context, 10, DateTimeOffset.UtcNow, CancellationToken.None);

        claim.Rows.Should().HaveCount(1);
    }

    /// <summary>Builds a dispatcher host; <paramref name="knowsTypes"/> false is a replica of an older version that has no event type registered.</summary>
    private ServiceProvider BuildProvider(Action<OutboxDispatcherOptions>? configure = null, bool retrying = false, bool knowsTypes = true, TransientFaultInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(_logs));
        services.AddScannedHandlerDependencies();
        if (knowsTypes)
            services.AddInMemoryEventBus(typeof(PingHandler).Assembly);
        else
            services.AddInMemoryReliability();
        services.Replace(ServiceDescriptor.Singleton<IEventBus>(_bus));
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_time));
        services.AddDbContext<OutboxInboxTestDbContext>(
            builder => builder
                .UseNpgsql(fixture.ConnectionString, npgsql => { if (retrying) npgsql.EnableRetryOnFailure(3); })
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(interceptor is null ? [] : [interceptor]));
        services.AddEfOutboxDispatcher<OutboxInboxTestDbContext>(configure);
        return services.BuildServiceProvider();
    }

    private async Task<List<Guid>> SeedAsync(ServiceProvider provider, int count, string? type = null, byte[]? payload = null, string? contentType = null, string? headersJson = null, DateTimeOffset? occurredOn = null)
    {
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OutboxInboxTestDbContext>();
        var serializer = scope.ServiceProvider.GetRequiredService<IMessageSerializer>();
        payload ??= serializer.Serialize(new PingEvent { Value = "v" }, typeof(PingEvent));
        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            context.Set<OutboxMessageEntity>().Add(new OutboxMessageEntity
            {
                Id = id,
                Type = type ?? typeof(PingEvent).FullName!,
                Payload = payload,
                ContentType = contentType ?? serializer.ContentType,
                HeadersJson = headersJson ?? "{}",
                OccurredOnUtc = occurredOn ?? _time.GetUtcNow().AddMilliseconds(i - 1000 * (1 + count)),
            });
        }

        await context.SaveChangesAsync();
        return ids;
    }

    private static async Task<int> DispatchAsync(ServiceProvider provider, int batchSize = 100, CancellationToken cancellationToken = default)
    {
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOutboxDispatcher>().DispatchAsync(batchSize, cancellationToken);
    }

    private async Task<OutboxMessageEntity> ReadAsync(Guid id)
    {
        await using var context = fixture.NewContext();
        return await context.Set<OutboxMessageEntity>().AsNoTracking().SingleAsync(row => row.Id == id);
    }

    /// <summary>A context with the outbox in a named schema and the default PascalCase column names.</summary>
    private sealed class SchemaContext(DbContextOptions<SchemaContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("msg");
            modelBuilder.ApplyOutboxModel();
        }
    }
}
