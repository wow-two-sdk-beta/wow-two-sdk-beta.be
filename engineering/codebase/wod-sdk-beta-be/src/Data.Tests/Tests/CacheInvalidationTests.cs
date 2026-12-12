using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using WoD.Sdk.Beta.Be.Caching.Invalidation;
using WoD.Sdk.Beta.Be.Caching.Invalidation.Extensions;
using WoD.Sdk.Beta.Be.Caching.Memory;
using WoD.Sdk.Beta.Be.Data.EntityFrameworkCore;
using WoD.Sdk.Beta.Be.Data.Notifications;
using WoD.Sdk.Beta.Be.Data.Tests.Harness;
using WoD.Sdk.Beta.Be.Mediator.Idempotency;
using WoD.Sdk.Beta.Be.Testing.Data.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Data.Tests.Tests;

/// <summary>Committed invalidations reach every listening host; rollbacks never do; a lost listener resubscribes; one connection serves every channel.</summary>
[Collection(DataTestCollection.Name)]
public sealed class CacheInvalidationTests(DataTestDb testDb)
    : RelationalTestBase<DataTestDb, DataTestDbContext>(testDb)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);
    private readonly string _channel = "wod_test_" + Guid.NewGuid().ToString("N");

    [Fact]
    public async Task CommittedInvalidations_ReachEveryHost_AndRollbacksDoNot()
    {
        var first = new RecordingHandler();
        var second = new RecordingHandler();
        using IHost firstHost = await StartAsync(first, "first");
        using IHost secondHost = await StartAsync(second, "second");
        await WaitUntilAsync(() => first.LocalCount == 1 && second.LocalCount == 1);

        await using var context = TestDb.NewContext();
        await using (var rolledBack = await context.Database.BeginTransactionAsync())
        {
            await context.Database.PublishCacheKeyInvalidationAsync("code:discarded", _channel);
            await rolledBack.RollbackAsync();
        }

        await using (var committed = await context.Database.BeginTransactionAsync())
        {
            await context.Database.PublishCacheKeyInvalidationAsync("code:abc", _channel);
            await context.Database.PublishCacheTagInvalidationAsync("codes", _channel);
            await Task.Delay(300);
            Assert.Empty(first.Keys);
            await committed.CommitAsync();
        }

        await WaitUntilAsync(() => first.Keys.Contains("code:abc") && second.Keys.Contains("code:abc")
            && first.Tags.Contains("codes") && second.Tags.Contains("codes"));
        Assert.DoesNotContain("code:discarded", first.Keys);
        await StopAsync(firstHost, secondHost);
    }

    [Fact]
    public async Task LostListener_ReconnectsAndEvictsTheLocalTier()
    {
        var handler = new RecordingHandler();
        string application = "wod-invalidation-" + Guid.NewGuid().ToString("N")[..12];
        using IHost host = await StartAsync(handler, application);
        await WaitUntilAsync(() => handler.LocalCount == 1);

        await using var context = TestDb.NewContext();
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = {application}");
        await WaitUntilAsync(() => handler.LocalCount == 2);

        await context.Database.PublishCacheKeyInvalidationAsync("code:after-reconnect", _channel);
        await WaitUntilAsync(() => handler.Keys.Contains("code:after-reconnect"));
        await StopAsync(host);
    }

    [Fact]
    public async Task HandlerFaultOutsideTheListedTypes_IsRetriedInsteadOfStoppingTheHost()
    {
        var handler = new RecordingHandler(failFirstEvictLocal: true);
        using IHost host = await StartAsync(handler, "wod-invalidation-" + Guid.NewGuid().ToString("N")[..12]);
        await WaitUntilAsync(() => handler.LocalCount == 2);

        await using var context = TestDb.NewContext();
        await context.Database.PublishCacheKeyInvalidationAsync("code:after-fault", _channel);
        await WaitUntilAsync(() => handler.Keys.Contains("code:after-fault"));
        await StopAsync(host);
    }

    [Fact]
    public async Task MemoryCacheHandler_EvictsOnlyTheCommittedKey()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddPostgresNotifications(options => options.ConnectionString = TestDb.ConnectionString);
        builder.Services.AddPostgresCacheInvalidation(options => options.Channel = _channel);
        builder.Services.AddMemoryCacheInvalidationHandler();
        using IHost host = builder.Build();
        var cache = host.Services.GetRequiredService<IMemoryCache>();
        cache.Set("code:sentinel", 1);
        await host.StartAsync();
        await WaitUntilAsync(() => !cache.TryGetValue("code:sentinel", out _));   // subscribing evicts everything

        cache.Set("code:abc", 1);
        cache.Set("code:keep", 1);
        await using var context = TestDb.NewContext();
        await context.Database.PublishCacheKeyInvalidationAsync("code:abc", _channel);

        await WaitUntilAsync(() => !cache.TryGetValue("code:abc", out _));
        Assert.True(cache.TryGetValue("code:keep", out _));
        Assert.IsType<MemoryCacheInvalidationHandler>(host.Services.GetRequiredService<ICacheInvalidationHandler>());
        await StopAsync(host);
    }

    [Fact]
    public async Task Listener_ShouldDeliverEachChannelToItsOwnHandlers()
    {
        string application = "wod-notifications-" + Guid.NewGuid().ToString("N")[..12];
        string channelA = _channel + "_a";
        string channelB = _channel + "_b";
        var handlerA = new ChannelHandler(channelA);
        var handlerB = new ChannelHandler(channelB);
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handlerA);
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handlerB);
        AddNotifications(builder, application);
        using IHost host = builder.Build();
        await host.StartAsync();
        await WaitUntilAsync(() => handlerA.SubscribedCount == 1 && handlerB.SubscribedCount == 1);

        await using var context = TestDb.NewContext();
        long connections = await context.Database
            .SqlQuery<long>($"SELECT count(*) AS \"Value\" FROM pg_stat_activity WHERE application_name = {application}")
            .SingleAsync();
        Assert.Equal(1, connections);

        var sender = host.Services.GetRequiredService<IPostgresNotificationSender>();
        await sender.SendAsync(channelA, "for-a");
        await sender.SendAsync(channelB, "for-b");
        await WaitUntilAsync(() => handlerA.Payloads.Contains("for-a") && handlerB.Payloads.Contains("for-b"));
        Assert.DoesNotContain("for-b", handlerA.Payloads);
        Assert.DoesNotContain("for-a", handlerB.Payloads);
        await StopAsync(host);
    }

    [Fact]
    public async Task Listener_ShouldCallOnSubscribedOnEveryHandler_AfterEachReconnect()
    {
        string application = "wod-notifications-" + Guid.NewGuid().ToString("N")[..12];
        var handlerA = new ChannelHandler(_channel + "_a");
        var handlerB = new ChannelHandler(_channel + "_b");
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handlerA);
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handlerB);
        AddNotifications(builder, application);
        using IHost host = builder.Build();
        await host.StartAsync();
        await WaitUntilAsync(() => handlerA.SubscribedCount == 1 && handlerB.SubscribedCount == 1);

        await using var context = TestDb.NewContext();
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = {application}");
        await WaitUntilAsync(() => handlerA.SubscribedCount == 2 && handlerB.SubscribedCount == 2);

        await host.Services.GetRequiredService<IPostgresNotificationSender>().SendAsync(handlerA.Channel, "after-reconnect");
        await WaitUntilAsync(() => handlerA.Payloads.Contains("after-reconnect"));
        await StopAsync(host);
    }

    [Fact]
    public async Task Reconnect_ShouldKeepAnIdempotentResponseStoredBefore_WhileClearingTheSharedMemoryCache()
    {
        string application = "wod-notifications-" + Guid.NewGuid().ToString("N")[..12];
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        AddNotifications(builder, application);
        builder.Services.AddPostgresCacheInvalidation(options => options.Channel = _channel);
        builder.Services.AddMemoryCacheInvalidationHandler();
        builder.Services.AddMediatorDeduplicatingInterceptor();
        using IHost host = builder.Build();
        var cache = host.Services.GetRequiredService<IMemoryCache>();
        cache.Set("sentinel", 1);
        await host.StartAsync();
        await WaitUntilAsync(() => !cache.TryGetValue("sentinel", out _));   // the first subscription evicts the shared cache

        var store = host.Services.GetRequiredService<IIdempotencyRepository>();
        var first = await store.TryAcquireAsync("payment-1", typeof(string), CancellationToken.None);
        await store.StoreAsync("payment-1", first.Ownership, "receipt-1", TimeSpan.FromMinutes(5), CancellationToken.None);
        cache.Set("code:cached", 1);

        await using var context = TestDb.NewContext();
        await context.Database.ExecuteSqlAsync(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = {application}");
        await WaitUntilAsync(() => !cache.TryGetValue("code:cached", out _));   // the reconnect cleared the shared cache

        var retry = await store.TryAcquireAsync("payment-1", typeof(string), CancellationToken.None);
        Assert.False(retry.Acquired);
        Assert.Equal("receipt-1", retry.CachedResponse);
        await StopAsync(host);
    }

    [Fact]
    public async Task Listener_ShouldDeliverANotificationThatArrivesBetweenTwoListenCommands()
    {
        var handlerA = new ChannelHandler(_channel + "_a");
        var handlerB = new ChannelHandler(_channel + "_b");
        var database = new NpgsqlConnectionStringBuilder(TestDb.ConnectionString);
        await using var proxy = new HoldingPostgresProxy(database.Host!, database.Port, $"LISTEN \"{handlerB.Channel}\"");
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handlerA);
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handlerB);
        builder.Services.AddPostgresNotifications(options =>
            options.ConnectionString = new NpgsqlConnectionStringBuilder(TestDb.ConnectionString)
            {
                Host = "127.0.0.1",
                Port = proxy.Port,
                SslMode = SslMode.Disable,
            }.ConnectionString);
        using IHost host = builder.Build();
        await host.StartAsync();
        await proxy.Held.WaitAsync(Patience);   // LISTEN a is done; LISTEN b waits at the proxy

        await using var context = TestDb.NewContext();
        await context.Database.ExecuteSqlAsync($"SELECT pg_notify({handlerA.Channel}, {"between"})");
        await Task.Delay(500);   // the listener reads it while it waits for LISTEN b
        proxy.Release();

        await WaitUntilAsync(() => handlerB.SubscribedCount == 1);
        await WaitUntilAsync(() => handlerA.Payloads.Contains("between"));
        await StopAsync(host);
    }

    [Fact]
    public async Task Listener_ShouldLogAndKeepTheConnection_WhenAHandlerThrowsACancellation()
    {
        var log = new EventLog();
        var handler = new ChannelHandler(_channel + "_a", cancelFirstPayload: true);
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Logging.AddProvider(log);
        builder.Services.AddSingleton<IPostgresNotificationHandler>(handler);
        AddNotifications(builder, "wod-notifications-" + Guid.NewGuid().ToString("N")[..12]);
        using IHost host = builder.Build();
        await host.StartAsync();
        await WaitUntilAsync(() => handler.SubscribedCount == 1);

        var sender = host.Services.GetRequiredService<IPostgresNotificationSender>();
        await sender.SendAsync(handler.Channel, "cancelled");
        await WaitUntilAsync(() => log.EventIds.Contains(9024));
        await sender.SendAsync(handler.Channel, "after");
        await WaitUntilAsync(() => handler.Payloads.Contains("after"));

        Assert.Equal(1, handler.SubscribedCount);
        Assert.DoesNotContain(9022, log.EventIds);
        await StopAsync(host);
    }

    [Fact]
    public async Task Sender_ShouldRefuseAPayloadOverTheLimit()
    {
        var services = new ServiceCollection();
        services.AddPostgresNotifications(options => options.ConnectionString = TestDb.ConnectionString);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var sender = provider.GetRequiredService<IPostgresNotificationSender>();

        await Assert.ThrowsAsync<ArgumentException>(() => sender.SendAsync(_channel, new string('x', PostgresNotificationConstants.MaxPayloadBytes + 1)));
        await Assert.ThrowsAsync<ArgumentException>(() => sender.SendAsync(_channel, new string('\u00e9', PostgresNotificationConstants.MaxPayloadBytes / 2 + 1)));
        await sender.SendAsync(_channel, new string('x', PostgresNotificationConstants.MaxPayloadBytes));
    }

    [Fact]
    public async Task MemoryCacheHandler_TagInvalidation_ShouldEvictOnlyTaggedEntries()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddPostgresNotifications(options => options.ConnectionString = TestDb.ConnectionString);
        builder.Services.AddPostgresCacheInvalidation(options => options.Channel = _channel);
        builder.Services.AddMemoryCacheInvalidationHandler();
        using IHost host = builder.Build();
        var cache = host.Services.GetRequiredService<IMemoryCache>();
        cache.Set("code:sentinel", 1);
        await host.StartAsync();
        await WaitUntilAsync(() => !cache.TryGetValue("code:sentinel", out _));   // subscribing evicts the local tier

        var tags = host.Services.GetRequiredService<IMemoryCacheTags>();
        cache.Set("code:tagged", 1, tags.Tag(new MemoryCacheEntryOptions(), "codes"));
        cache.Set("code:other", 1, tags.Tag(new MemoryCacheEntryOptions(), "others"));
        cache.Set("code:untagged", 1);
        cache.Set("code:barrier", 1);
        await using var context = TestDb.NewContext();
        await context.Database.PublishCacheTagInvalidationAsync("codes", _channel);
        await context.Database.PublishCacheKeyInvalidationAsync("code:barrier", _channel);   // payloads arrive in order

        await WaitUntilAsync(() => !cache.TryGetValue("code:barrier", out _));
        Assert.False(cache.TryGetValue("code:tagged", out _));
        Assert.True(cache.TryGetValue("code:other", out _));
        Assert.True(cache.TryGetValue("code:untagged", out _));
        await StopAsync(host);
    }

    [Fact]
    public void Registration_ListensOnThePersistenceDatabase_WhenNoConnectionIsSet()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new DatabaseSettings { ConnectionString = TestDb.ConnectionString });
        services.AddPostgresCacheInvalidation();
        using var provider = services.BuildServiceProvider();

        Assert.Equal(TestDb.ConnectionString, provider.GetRequiredService<PostgresNotificationOptions>().ConnectionString);
    }

    private async Task<IHost> StartAsync(RecordingHandler handler, string application)
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ICacheInvalidationHandler>(handler);
        AddNotifications(builder, application);
        builder.Services.AddPostgresCacheInvalidation(options => options.Channel = _channel);
        IHost host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private void AddNotifications(HostApplicationBuilder builder, string application) =>
        builder.Services.AddPostgresNotifications(options =>
        {
            options.ConnectionString = TestDb.ConnectionString + ";Application Name=" + application;
            options.ReconnectDelay = TimeSpan.FromMilliseconds(100);
        });

    private static async Task StopAsync(params IHost[] hosts)
    {
        foreach (IHost host in hosts)
        {
            await host.StopAsync();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The listener did not reach the expected state in time.");
            await Task.Delay(25);
        }
    }

    private sealed class RecordingHandler(bool failFirstEvictLocal = false) : ICacheInvalidationHandler
    {
        private int _localCount;

        public ConcurrentBag<string> Keys { get; } = [];

        public ConcurrentBag<string> Tags { get; } = [];

        public int LocalCount => Volatile.Read(ref _localCount);

        public ValueTask InvalidateKeyAsync(string key, CancellationToken cancellationToken)
        {
            Keys.Add(key);
            return ValueTask.CompletedTask;
        }

        public ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken)
        {
            Tags.Add(tag);
            return ValueTask.CompletedTask;
        }

        public ValueTask InvalidateLocalAsync(CancellationToken cancellationToken)
        {
            int count = Interlocked.Increment(ref _localCount);
            return failFirstEvictLocal && count == 1 ? throw new NotSupportedException("cache") : ValueTask.CompletedTask;
        }
    }

    private sealed class ChannelHandler(string channel, bool cancelFirstPayload = false) : IPostgresNotificationHandler
    {
        private int _subscribedCount;
        private int _handled;

        public string Channel { get; } = channel;

        public ConcurrentBag<string> Payloads { get; } = [];

        public int SubscribedCount => Volatile.Read(ref _subscribedCount);

        public ValueTask OnSubscribedAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _subscribedCount);
            return ValueTask.CompletedTask;
        }

        public ValueTask HandleAsync(string payload, CancellationToken cancellationToken)
        {
            Payloads.Add(payload);
            return cancelFirstPayload && Interlocked.Increment(ref _handled) == 1
                ? throw new OperationCanceledException("the handler's own timeout")
                : ValueTask.CompletedTask;
        }
    }
}
