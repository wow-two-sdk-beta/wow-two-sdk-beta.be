# Memory cache

> Plain `IMemoryCache`, with tags so one call evicts a group of entries.

```csharp
builder.Services.AddMemoryCacheTags();   // IMemoryCache + IMemoryCacheTags

cache.Set($"code:{slug}", code, tags.Tag(new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(10) }, "codes"));
tags.Evict("codes");   // true when an entry carried the tag; every tagged entry is gone on the next read
```

- `AddInMemoryCaching()` registers `IMemoryCache` alone; prefer `AddHybridCaching()` unless the entries are live objects.
- `Tag` adds one expiration token per tag, so an entry may carry several tags and is evicted when any of them is evicted.
- Build one options instance per entry: `Tag` counts the entry once, so a reused instance would release the tag early.
- `Tag` validates every tag before it counts any; options that are tagged but never stored leave their tags' state until `Evict(tag)`, so tag at the `Set` call.
- `Evict` returns false once no live entry carries the tag; a tag's state lives only while an entry carries it.
- `AddMemoryCacheInvalidationHandler()` calls `AddMemoryCacheTags()`: a tag notification evicts the entries written through `IMemoryCacheTags` and leaves untagged ones ([invalidation.md](../Invalidation/invalidation.md)).
