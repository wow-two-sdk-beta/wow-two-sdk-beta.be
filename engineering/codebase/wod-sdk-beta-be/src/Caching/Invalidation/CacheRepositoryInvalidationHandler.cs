using Microsoft.Extensions.Caching.Memory;
using WoD.Sdk.Beta.Be.Caching.Core;

namespace WoD.Sdk.Beta.Be.Caching.Invalidation;

/// <summary>Handles invalidations by evicting from the SDK cache facade.</summary>
/// <param name="cache">The HybridCache-backed cache repository.</param>
/// <param name="memory">The host's memory cache, where HybridCache keeps its in-process tier; null takes the fallback below.</param>
public sealed class CacheRepositoryInvalidationHandler(ICacheRepository cache, IMemoryCache? memory = null) : ICacheInvalidationHandler
{
    private const string AllTag = "*";

    /// <inheritdoc />
    public ValueTask InvalidateKeyAsync(string key, CancellationToken cancellationToken) =>
        cache.RemoveAsync(key, cancellationToken);

    /// <inheritdoc />
    public ValueTask InvalidateTagAsync(string tag, CancellationToken cancellationToken) =>
        cache.RemoveByTagAsync(tag, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    ///   - clears the host's whole <see cref="MemoryCache"/>, which holds HybridCache's in-process tier, and leaves the shared tier
    ///   - without a <see cref="MemoryCache"/> it falls back to the <c>*</c> tag, which HybridCache also writes to the shared tier, so every host drops its shared reads
    /// </remarks>
    public ValueTask InvalidateLocalAsync(CancellationToken cancellationToken)
    {
        if (memory is MemoryCache local)
        {
            local.Clear();
            return ValueTask.CompletedTask;
        }

        return cache.RemoveByTagAsync(AllTag, cancellationToken);
    }
}
