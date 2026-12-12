using AwesomeAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using WoD.Sdk.Beta.Be.Caching.Memory;
using Xunit;

namespace WoD.Sdk.Beta.Be.Foundation.Tests.Caching;

/// <summary>One call evicts every memory entry written with a tag, and only those.</summary>
public sealed class MemoryCacheTagsTests
{
    [Fact]
    public void Evict_ShouldRemoveOnlyEntriesWrittenWithTheTag()
    {
        using ServiceProvider provider = Provider();
        var cache = provider.GetRequiredService<IMemoryCache>();
        var tags = provider.GetRequiredService<IMemoryCacheTags>();
        cache.Set("a:1", 1, tags.Tag(new MemoryCacheEntryOptions(), "a"));
        cache.Set("a:2", 2, tags.Tag(new MemoryCacheEntryOptions(), "a"));
        cache.Set("b:1", 3, tags.Tag(new MemoryCacheEntryOptions(), "b"));
        cache.Set("untagged", 4);

        tags.Evict("a").Should().BeTrue();

        cache.TryGetValue("a:1", out _).Should().BeFalse();
        cache.TryGetValue("a:2", out _).Should().BeFalse();
        cache.TryGetValue("b:1", out _).Should().BeTrue();
        cache.TryGetValue("untagged", out _).Should().BeTrue();
        tags.Evict("missing").Should().BeFalse();
    }

    [Fact]
    public async Task Evict_ShouldReturnFalse_OnceTheTagsLastEntryIsGone()
    {
        using ServiceProvider provider = Provider();
        var cache = provider.GetRequiredService<IMemoryCache>();
        var tags = provider.GetRequiredService<IMemoryCacheTags>();
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MemoryCacheEntryOptions options = tags.Tag(new MemoryCacheEntryOptions(), "a");
        options.RegisterPostEvictionCallback((_, _, _, _) => gone.TrySetResult());   // runs after the tag's own release callback
        cache.Set("a:1", 1, options);

        cache.Remove("a:1");
        await gone.Task.WaitAsync(TimeSpan.FromSeconds(15));

        tags.Evict("a").Should().BeFalse();
    }

    [Fact]
    public void Tag_ShouldKeepAnEntryWithTwoTags_UntilEitherIsEvicted()
    {
        using ServiceProvider provider = Provider();
        var cache = provider.GetRequiredService<IMemoryCache>();
        var tags = provider.GetRequiredService<IMemoryCacheTags>();
        cache.Set("first", 1, tags.Tag(new MemoryCacheEntryOptions(), "a", "b"));
        cache.Set("second", 2, tags.Tag(new MemoryCacheEntryOptions(), "a", "b"));

        tags.Evict("unrelated").Should().BeFalse();
        cache.TryGetValue("first", out _).Should().BeTrue();
        cache.TryGetValue("second", out _).Should().BeTrue();

        tags.Evict("a").Should().BeTrue();
        cache.TryGetValue("first", out _).Should().BeFalse();
        cache.TryGetValue("second", out _).Should().BeFalse();

        cache.Set("third", 3, tags.Tag(new MemoryCacheEntryOptions(), "a", "b"));
        tags.Evict("b").Should().BeTrue();
        cache.TryGetValue("third", out _).Should().BeFalse();
    }

    [Fact]
    public void Tag_ShouldLeaveNoStateBehind_WhenALaterTagIsInvalid()
    {
        using ServiceProvider provider = Provider();
        var tags = provider.GetRequiredService<IMemoryCacheTags>();

        FluentActions.Invoking(() => tags.Tag(new MemoryCacheEntryOptions(), "valid", " ")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => tags.Tag(new MemoryCacheEntryOptions(), "other", null!)).Should().Throw<ArgumentNullException>();

        tags.Evict("valid").Should().BeFalse();
        tags.Evict("other").Should().BeFalse();
    }

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddMemoryCacheTags();
        return services.BuildServiceProvider();
    }
}
