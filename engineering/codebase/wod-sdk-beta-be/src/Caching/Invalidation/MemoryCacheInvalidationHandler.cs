using Microsoft.Extensions.Caching.Memory;
using WoD.Sdk.Beta.Be.Caching.Memory;

namespace WoD.Sdk.Beta.Be.Caching.Invalidation;

/// <summary>Handles invalidations by evicting from the in-process <see cref="IMemoryCache"/>.</summary>
/// <remarks>
///   - a key invalidation evicts that entry only
///   - a tag invalidation evicts the entries written through <see cref="IMemoryCacheTags"/> with that tag; untagged entries stay
///   - a reconnect clears the whole memory cache, since notifications may have been missed
/// </remarks>
public sealed class MemoryCacheInvalidationHandler : ICacheInvalidationHandler
{
    private readonly MemoryCache _cache;
    private readonly IMemoryCacheTags _tags;

    /// <summary>Creates the handler over the host's memory cache.</summary>
    /// <param name="cache">The memory cache; must be the default <see cref="MemoryCache"/>, which can be cleared.</param>
    /// <param name="tags">The tags the entries were written with.</param>
    /// <exception cref="ArgumentException">The cache is another implementation.</exception>
    public MemoryCacheInvalidationHandler(IMemoryCache cache, IMemoryCacheTags tags)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(tags);
        _tags = tags;
        _cache = cache as MemoryCache
            ?? throw new ArgumentException("Memory cache invalidation requires the default MemoryCache implementation.", nameof(cache));
    }

    /// <inheritdoc />
    public ValueTask InvalidateKeyAsync(string key, CancellationToken cancellationToken)
    {
        _cache.Remove(key);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken)
    {
        _tags.Evict(tag);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask InvalidateLocalAsync(CancellationToken cancellationToken)
    {
        _cache.Clear();
        return ValueTask.CompletedTask;
    }
}
