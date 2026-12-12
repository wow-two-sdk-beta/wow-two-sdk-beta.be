# Caching

*Two-tier caching over .NET HybridCache — L1 in-process + optional L2 Redis, with stampede protection and tag invalidation, behind a small `ICacheRepository` facade.*

Namespace root: `WoD.Sdk.Beta.Be.Caching`.

## Surface

| Folder | Surface | Role |
|---|---|---|
| `Core/` | `ICacheRepository`, `CacheEntryOptions`, `CacheResult`, `ICacheKeyBuilder` / `CacheKeyBuilder` | Provider-neutral facade + key convention |
| `Hybrid/` | `AddHybridCaching(configure?)`, `HybridCacheRepository`, `HybridCacheConventionOptions` | HybridCache default (the `ICacheRepository` impl) |
| `Redis/` | `AddRedisDistributedCache(connStr, instanceName?)` | Redis L2 backend (auto-used by HybridCache) |
| `Memory/` | `AddInMemoryCaching()`, `AddMemoryCacheTags()` | Plain `IMemoryCache`, with tags that evict a group of entries ([memory.md](Memory/memory.md)); the shared `IMemoryCache` holds cache only: a reconnect clears it, so state lives in a private `MemoryCache` |
| `Invalidation/` | `AddPostgresCacheInvalidation(...)`, `PublishCacheKeyInvalidationAsync` | Commit-aware eviction across hosts over PostgreSQL notifications ([invalidation.md](Invalidation/invalidation.md)) |

## Quickstart

```csharp
builder.Services
    .AddHybridCaching(o => o.DefaultExpiration = TimeSpan.FromMinutes(10))
    .AddRedisDistributedCache(cfg.GetConnectionString("redis")!, instanceName: "app:");  // omit → L1-only

public sealed class Catalog(ICacheRepository cache, ICacheKeyBuilder keys)
{
    public ValueTask<Product> GetAsync(int id, CancellationToken ct) =>
        cache.GetOrCreateAsync(
            keys.Build("product", id.ToString()),
            _ => LoadAsync(id, ct),
            new CacheEntryOptions { Expiration = TimeSpan.FromMinutes(30), Tags = ["catalog"] },
            ct);

    public ValueTask InvalidateCatalog(CancellationToken ct) => cache.RemoveByTagAsync("catalog", ct);
}
```

## Notes

- `GetOrCreateAsync` coalesces concurrent misses for the same key (stampede protection) — the factory runs once.
- `GetOrCreateUnlessTransientAsync` lets the factory refuse caching: return `CacheResult.Keep(value)` to cache, or
  `CacheResult.Transient(value)` to hand a fallback to every coalesced caller and retry on the next call. It is a default
  interface method over `GetOrCreateAsync`, so it works on any `ICacheRepository` that never caches a throwing factory.

```csharp
var rates = await cache.GetOrCreateUnlessTransientAsync("fx:usd", async ct =>
    await provider.TryGetRatesAsync(ct) is { } live ? CacheResult.Keep(live) : CacheResult.Transient(Rates.Stale));
```
- Tags enable group eviction (`RemoveByTagAsync`) across both tiers.
- Register a Redis `IDistributedCache` (via `AddRedisDistributedCache`) and HybridCache uses it as L2 automatically — no other wiring.
- Defaults: 5 min total / 1 min L1 / 1 MB max payload — tune via `AddHybridCaching(o => …)` or the host section
  `Caching:Hybrid`, which is applied last.
- An entry that no longer deserializes (written before its type changed shape) is dropped and recomputed by default;
  `Caching:Hybrid:DeserializationFailure = Throw` surfaces `CacheDeserializationException` (key, type, cause) instead.
  Values serialize as UTF-8 JSON through `JsonCacheSerializerFactory`; strings and byte arrays keep HybridCache's own.
- HybridCache deserializes a fresh copy of a mutable `T` for every caller, the first included, so a throwing serializer
  fails the factory's own result too.
- HybridCache ignores `MemoryDistributedCache` as L2 (redundant with L1): a two-host L2 test needs a dictionary-backed
  `IDistributedCache` (`HybridCacheDeserializationTests`).

## Roadmap (not yet built)

- FusionCache alt (fail-safe / soft-timeout) · SqlServer / Cosmos L2 backends · per-tenant key-prefix decorator (pairs with the Tenancy vector) · ETag/OutputCache bridge (Web).
