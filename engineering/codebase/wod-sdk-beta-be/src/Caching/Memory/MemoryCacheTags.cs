using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace WoD.Sdk.Beta.Be.Caching.Memory;

/// <summary>Tags memory entries with one cancellation token per tag, counted so a tag's state lives only while an entry carries it.</summary>
internal sealed class MemoryCacheTags : IMemoryCacheTags
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TagState> _tags = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public MemoryCacheEntryOptions Tag(MemoryCacheEntryOptions options, params IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tags);
        string[] distinct = [.. tags.Distinct(StringComparer.Ordinal)];
        foreach (string tag in distinct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        }

        foreach (string tag in distinct)
        {
            TagState state;
            IChangeToken token;
            lock (_gate)
            {
                if (!_tags.TryGetValue(tag, out state!))
                {
                    state = new TagState();
                    _tags[tag] = state;
                }

                state.Entries++;
                token = new CancellationChangeToken(state.Source.Token);
            }

            options.AddExpirationToken(token);
            options.RegisterPostEvictionCallback(static (_, _, _, held) => ((Hold)held!).Release(), new Hold(this, tag, state));
        }

        return options;
    }

    /// <inheritdoc />
    public bool Evict(string tag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        TagState? state;
        lock (_gate)
        {
            if (!_tags.Remove(tag, out state))
            {
                return false;
            }

            state.Detached = true;
        }

        try
        {
            state.Source.Cancel();
        }
        finally
        {
            bool dispose;
            lock (_gate)
            {
                state.Cancelled = true;
                dispose = state.Entries == 0;
            }

            if (dispose)
            {
                state.Source.Dispose();
            }
        }

        return true;
    }

    private void Release(string tag, TagState state)
    {
        bool dispose;
        lock (_gate)
        {
            state.Entries--;
            if (state.Entries > 0)
            {
                return;
            }

            if (!state.Detached)
            {
                _tags.Remove(tag);
            }

            dispose = !state.Detached || state.Cancelled;
        }

        if (dispose)
        {
            state.Source.Dispose();
        }
    }

    private sealed class TagState
    {
        public CancellationTokenSource Source { get; } = new();

        public int Entries { get; set; }

        public bool Detached { get; set; }

        public bool Cancelled { get; set; }
    }

    private sealed class Hold(MemoryCacheTags owner, string tag, TagState state)
    {
        private int _released;

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(tag, state);
            }
        }
    }
}
