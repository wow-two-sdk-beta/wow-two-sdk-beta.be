using Microsoft.Extensions.Caching.Memory;

namespace WoD.Sdk.Beta.Be.Caching.Memory;

/// <summary>Tags <see cref="IMemoryCache"/> entries so one call evicts every entry of a tag.</summary>
/// <remarks>Build one options instance per entry: its tags count that entry once. Options that are tagged but never stored leave their tags' state until <see cref="Evict"/>.</remarks>
public interface IMemoryCacheTags
{
    /// <summary>Adds one expiration token per tag to <paramref name="options"/>; an invalid tag throws before any tag is counted.</summary>
    /// <param name="options">The options of the entry about to be written.</param>
    /// <param name="tags">The tags the entry carries.</param>
    /// <returns><paramref name="options"/>, for chaining into <c>Set</c>.</returns>
    MemoryCacheEntryOptions Tag(MemoryCacheEntryOptions options, params IEnumerable<string> tags);

    /// <summary>Evicts every live entry written with <paramref name="tag"/>; false when none carries it.</summary>
    /// <param name="tag">The tag to evict.</param>
    bool Evict(string tag);
}
