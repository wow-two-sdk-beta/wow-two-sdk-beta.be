using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using WoD.Sdk.Beta.Be.Data.Notifications;
using WoD.Sdk.Beta.Be.Data.Tests.Harness;
using WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations;
using WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;
using WoD.Sdk.Beta.Be.Testing.Data.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Data.Tests.Tests;

/// <summary>A person-operation signal heard on one host cancels the person's operations on every other host on the database, and never twice on its own.</summary>
[Collection(DataTestCollection.Name)]
public sealed class PostgresPersonOperationRelayTests(DataTestDb testDb)
    : RelationalTestBase<DataTestDb, DataTestDbContext>(testDb)
{
    private const string Person = "person-1";
    private const string Organization = "org-1";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private readonly string _channel = "wod_test_" + Guid.NewGuid().ToString("N");
    private readonly List<IHost> _hosts = [];

    public override async Task DisposeAsync()
    {
        foreach (IHost host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task SignalOnOneHost_ShouldCancelTheOperationOnAnother()
    {
        var probeA = new ChannelProbe(_channel);
        var probeB = new ChannelProbe(_channel);
        IPersonOperationTracker trackerA = (await StartAsync(probeA)).GetRequiredService<IPersonOperationTracker>();
        IPersonOperationTracker trackerB = (await StartAsync(probeB)).GetRequiredService<IPersonOperationTracker>();
        await WaitUntilAsync(() => probeA.SubscribedCount == 1 && probeB.SubscribedCount == 1);
        using var live = trackerB.Begin(new PersonOperationDeclaration { Name = "live", Subject = Person, SessionId = "session-1" });
        using var background = trackerB.Begin(new PersonOperationDeclaration { Name = "background", Subject = Person, OrganizationId = Organization });

        Assert.Equal(0, await trackerA.SessionEndedAsync("session-1", Person));   // nothing runs on host A, and the count is local
        await WaitUntilAsync(() => live.CancellationToken.IsCancellationRequested);

        Assert.Equal(PersonOperationCancelReasonConstants.SessionEnded, live.CancelReason);
        Assert.False(background.CancellationToken.IsCancellationRequested, "a session end does not touch background work");

        await trackerA.AccessLostAsync(Person, Organization);
        await WaitUntilAsync(() => background.CancellationToken.IsCancellationRequested);

        Assert.Equal(PersonOperationCancelReasonConstants.AccessLost, background.CancelReason);
    }

    [Fact]
    public async Task OwnSignal_ShouldNotBeAppliedTwice()
    {
        var appliedA = new ConcurrentQueue<PersonOperationSignal>();
        var appliedB = new ConcurrentQueue<PersonOperationSignal>();
        IPersonOperationTracker trackerA = (await StartAsync(new ChannelProbe(_channel), appliedA)).GetRequiredService<IPersonOperationTracker>();
        IPersonOperationTracker trackerB = (await StartAsync(new ChannelProbe(_channel), appliedB)).GetRequiredService<IPersonOperationTracker>();
        await Task.Delay(500);   // both listeners are subscribed; the probes are not read here, the order below is the barrier
        using var onA = trackerA.Begin(new PersonOperationDeclaration { Name = "on-a", Subject = Person, SessionId = "session-a" });

        Assert.Equal(1, await trackerA.SessionEndedAsync("session-a", Person));
        await trackerB.SessionEndedAsync("session-b", Person);   // sent after A's, so it reaches A's connection after A's own
        await WaitUntilAsync(() => !appliedA.IsEmpty && !appliedB.IsEmpty);

        Assert.Equal(["session-b"], appliedA.Select(signal => signal.SessionId));   // A skipped its own notification
        Assert.Equal(["session-a"], appliedB.Select(signal => signal.SessionId));   // B skipped its own notification
        Assert.Equal(PersonOperationCancelReasonConstants.SessionEnded, onA.CancelReason);
    }

    private async Task<IServiceProvider> StartAsync(ChannelProbe probe, ConcurrentQueue<PersonOperationSignal>? applied = null)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IPostgresNotificationHandler>(probe);
        builder.Services.AddPostgresNotifications(options =>
        {
            options.ConnectionString = TestDb.ConnectionString;
            options.ReconnectDelay = TimeSpan.FromMilliseconds(100);
        });
        builder.Services.AddPostgresPersonOperationRelay(options => options.Channel = _channel);
        if (applied is not null)
        {
            Type real = builder.Services.Last(descriptor => descriptor.ServiceType == typeof(IPersonOperationTracker)).ImplementationType!;
            builder.Services.Replace(ServiceDescriptor.Singleton<IPersonOperationTracker>(
                provider => new AppliedRecorder((IPersonOperationTracker)ActivatorUtilities.CreateInstance(provider, real), applied)));
        }

        IHost host = builder.Build();
        _hosts.Add(host);
        await host.StartAsync();
        return host.Services;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The relay did not reach the expected state in time.");
            await Task.Delay(25);
        }
    }

    /// <summary>Counts the subscriptions of one host's listener; registered first, it runs before the relay's handler.</summary>
    private sealed class ChannelProbe(string channel) : IPostgresNotificationHandler
    {
        private int _subscribedCount;

        public string Channel { get; } = channel;

        public int SubscribedCount => Volatile.Read(ref _subscribedCount);

        public ValueTask OnSubscribedAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _subscribedCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask HandleAsync(string payload, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    /// <summary>Wraps the real tracker and keeps every signal another host relayed to it.</summary>
    private sealed class AppliedRecorder(IPersonOperationTracker inner, ConcurrentQueue<PersonOperationSignal> applied) : IPersonOperationTracker
    {
        public PersonOperationLease Begin(PersonOperationDeclaration declaration, CancellationToken cancellationToken = default) =>
            inner.Begin(declaration, cancellationToken);

        public ValueTask<int> SessionEndedAsync(string sessionId, string subject, CancellationToken cancellationToken = default) =>
            inner.SessionEndedAsync(sessionId, subject, cancellationToken);

        public ValueTask<int> AccessLostAsync(string subject, string organizationId, CancellationToken cancellationToken = default) =>
            inner.AccessLostAsync(subject, organizationId, cancellationToken);

        public int ApplyRelayed(PersonOperationSignal signal)
        {
            applied.Enqueue(signal);
            return inner.ApplyRelayed(signal);
        }
    }
}
