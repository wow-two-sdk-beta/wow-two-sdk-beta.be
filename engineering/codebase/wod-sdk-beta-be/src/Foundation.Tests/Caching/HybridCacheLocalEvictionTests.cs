using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using WoD.Sdk.Beta.Be.Caching.Core;
using WoD.Sdk.Beta.Be.Caching.Hybrid;
using WoD.Sdk.Beta.Be.Caching.Invalidation;
using Xunit;

namespace WoD.Sdk.Beta.Be.Foundation.Tests.Caching;

/// <summary>A reconnect evicts one host's in-process tier and leaves the shared tier, and every other host, alone.</summary>
public sealed class HybridCacheLocalEvictionTests
{
    [Fact]
    public async Task InvalidateLocal_ShouldEvictOnlyThisHostsL1_AndKeepTheSharedL2()
    {
        var l2 = new CountingDictionaryCache();
        using ServiceProvider hostA = Host(l2);
        using ServiceProvider hostB = Host(l2);
        var cacheA = hostA.GetRequiredService<ICacheRepository>();
        var cacheB = hostB.GetRequiredService<ICacheRepository>();
        await cacheB.SetAsync("k", "value");
        (await cacheA.GetOrCreateAsync<string>("k", _ => throw new InvalidOperationException("A reads B's entry from the shared tier"))).Should().Be("value");

        await Handler(hostA).InvalidateLocalAsync(CancellationToken.None);
        int readsBefore = l2.Reads;
        int factoryRunsOnA = 0;
        int factoryRunsOnB = 0;
        var readA = await cacheA.GetOrCreateAsync("k", _ => { factoryRunsOnA++; return ValueTask.FromResult("recomputed"); });
        var readB = await cacheB.GetOrCreateAsync("k", _ => { factoryRunsOnB++; return ValueTask.FromResult("recomputed"); });

        readA.Should().Be("value");
        readB.Should().Be("value");
        factoryRunsOnA.Should().Be(0);
        factoryRunsOnB.Should().Be(0);
        (l2.Reads - readsBefore).Should().Be(1, "A's next read goes to the shared tier once; B's entry is still in its own L1");
    }

    private static ServiceProvider Host(IDistributedCache l2)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(l2);
        services.AddHybridCaching();
        return services.BuildServiceProvider();
    }

    private static CacheRepositoryInvalidationHandler Handler(IServiceProvider host) =>
        new CacheRepositoryInvalidationHandler(host.GetRequiredService<ICacheRepository>(), host.GetRequiredService<IMemoryCache>());

    /// <summary>A plain L2 that counts reads; HybridCache ignores <c>MemoryDistributedCache</c> as redundant with L1.</summary>
    private sealed class CountingDictionaryCache : IDistributedCache
    {
        private readonly ConcurrentDictionary<string, byte[]> _items = new(StringComparer.Ordinal);
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public byte[]? Get(string key)
        {
            Interlocked.Increment(ref _reads);
            return _items.TryGetValue(key, out var value) ? value : null;
        }

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => _items[key] = value;

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
        {
            Set(key, value, options);
            return Task.CompletedTask;
        }

        public void Refresh(string key)
        {
        }

        public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

        public void Remove(string key) => _items.TryRemove(key, out _);

        public Task RemoveAsync(string key, CancellationToken token = default)
        {
            Remove(key);
            return Task.CompletedTask;
        }
    }
}
