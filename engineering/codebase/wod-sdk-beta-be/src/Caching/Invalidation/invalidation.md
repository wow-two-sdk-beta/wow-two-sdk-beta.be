# Cache invalidation across hosts

> PostgreSQL notifications that reach every host only when the writing transaction commits.

```csharp
// Every host that caches: listen and evict through ICacheRepository.
builder.Services.AddHybridCaching();
builder.Services.AddPostgresCacheInvalidation();   // rides the host's notification connection: the AddPostgresPersistence database by default

// The writer: queue the invalidation inside the write's transaction.
await using var transaction = await db.Database.BeginTransactionAsync(ct);
code.Destination = request.Destination;
await db.SaveChangesAsync(ct);
await db.Database.PublishCacheKeyInvalidationAsync($"code:{code.Slug}", cancellationToken: ct);
await transaction.CommitAsync(ct);   // the notification leaves now; a rollback discards it
```

- Notifications travel through the database every host already shares; no broker or Redis is required. The connection and `ReconnectDelay` belong to `AddPostgresNotifications` ([notifications.md](../../Data/Notifications/notifications.md)); this folder sets the channel.
- `PublishCacheTagInvalidationAsync` evicts a whole tag; `ICacheRepository` tags map one to one.
- Each (re)subscription evicts this host's in-process tier only (`InvalidateLocalAsync`): notifications sent while it was disconnected are lost, but the shared tier is not cleared. Hosts that stayed connected keep it fresh, and entry lifetimes bound what a missed notification leaves stale there.
- The default handler clears the host's whole `MemoryCache`, where HybridCache keeps its in-process tier; with another `IMemoryCache` it falls back to the `*` tag, which also invalidates the shared tier for every host.
- A reconnect clears the shared `IMemoryCache`, so keep state there never: the SDK's own in-memory state (`InMemoryIdempotencyRepository`, hence HTTP idempotency and inbound webhook dedupe) holds a private `MemoryCache` and survives it; a component of yours that must survive a reconnect does the same.
- Any listener failure, a handler fault included, is logged and retried after `ReconnectDelay`; it never stops the host.
- Keep a lifetime on cached entries; it bounds staleness if a host misses a notification.
- Replace `CacheRepositoryInvalidationHandler` by registering another `ICacheInvalidationHandler` first.
- A host that caches live objects in `IMemoryCache` calls `AddMemoryCacheInvalidationHandler()`; a tag evicts the entries written through `IMemoryCacheTags` ([memory.md](../Memory/memory.md)), and untagged entries stay.
- PostgreSQL only; payloads stay under 8,000 bytes.
