using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using WoD.Sdk.Beta.Be.Messaging.Reliability;
using WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>The EF inbox against a real Postgres: dedupe under the SDK's retrying execution strategy, and pruning by age.</summary>
public sealed class EfInboxTests(PostgresOutboxFixture fixture) : IClassFixture<PostgresOutboxFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Dedupes_under_a_retrying_execution_strategy()
    {
        await using var provider = BuildProvider(retrying: true);
        var handled = 0;

        async Task<bool> ProcessAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IInboxProcessor>().ProcessOnceAsync(
                "message-1",
                _ =>
                {
                    handled++;
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);
        }

        (await ProcessAsync()).Should().BeTrue();
        (await ProcessAsync()).Should().BeFalse();
        handled.Should().Be(1);
    }

    [Fact]
    public async Task A_transient_fault_on_the_first_insert_replays_the_unit_and_the_handler_runs_once_for_the_message_id()
    {
        var fault = new TransientFaultInterceptor(sql => sql.StartsWith("INSERT INTO inbox_messages", StringComparison.Ordinal));
        await using var provider = BuildProvider(retrying: true, interceptor: fault);
        var handled = 0;

        async Task<bool> ProcessAsync()
        {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IInboxProcessor>().ProcessOnceAsync(
                "message-1",
                _ =>
                {
                    handled++;
                    return ValueTask.CompletedTask;
                },
                CancellationToken.None);
        }

        (await ProcessAsync()).Should().BeTrue(); // the first attempt failed before the handler; the replay ran it
        fault.Fired.Should().Be(1);
        handled.Should().Be(1);
        (await ProcessAsync()).Should().BeFalse(); // the same message id again is a duplicate
        handled.Should().Be(1);

        await using var verify = fixture.NewContext();
        (await verify.Set<InboxMessageEntity>().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Prunes_rows_older_than_the_retention_in_batches()
    {
        await using var provider = BuildProvider(configure: o =>
        {
            o.Retention = TimeSpan.FromDays(1);
            o.PruneBatchSize = 2;
        });
        await using (var context = fixture.NewContext())
        {
            for (var i = 0; i < 5; i++)
                context.Set<InboxMessageEntity>().Add(new InboxMessageEntity { MessageId = $"old-{i}", SeenAtUtc = DateTimeOffset.UtcNow.AddDays(-2) });

            context.Set<InboxMessageEntity>().Add(new InboxMessageEntity { MessageId = "fresh", SeenAtUtc = DateTimeOffset.UtcNow.AddHours(-1) });
            await context.SaveChangesAsync();
        }

        await using var scope = provider.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IInboxPruner>().PruneAsync(CancellationToken.None)).Should().Be(5);

        await using var verify = fixture.NewContext();
        (await verify.Set<InboxMessageEntity>().Select(row => row.MessageId).ToListAsync()).Should().Equal("fresh");
    }

    [Fact]
    public async Task Registers_the_prune_job_with_the_periodic_job_primitive()
    {
        await using var provider = BuildProvider();

        provider.GetServices<IHostedService>().Select(service => service.GetType().Name).Should().Contain("PeriodicJobBackgroundService");
    }

    [Fact]
    public void Registering_the_inbox_twice_for_the_same_context_is_idempotent()
    {
        var services = new ServiceCollection();
        services.AddEfInbox<OutboxInboxTestDbContext>(o => o.Retention = TimeSpan.FromDays(3));

        var second = () => services.AddEfInbox<OutboxInboxTestDbContext>(o => o.Retention = TimeSpan.FromDays(9));

        second.Should().NotThrow();
        services.Count(descriptor => descriptor.ServiceType == typeof(IInboxPruner)).Should().Be(1);
    }

    private ServiceProvider BuildProvider(Action<EfInboxOptions>? configure = null, bool retrying = false, TransientFaultInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<OutboxInboxTestDbContext>(
            builder => builder
                .UseNpgsql(fixture.ConnectionString, npgsql => { if (retrying) npgsql.EnableRetryOnFailure(3); })
                .UseSnakeCaseNamingConvention()
                .AddInterceptors(interceptor is null ? [] : [interceptor]));
        services.AddEfInbox<OutboxInboxTestDbContext>(configure);
        return services.BuildServiceProvider();
    }
}
