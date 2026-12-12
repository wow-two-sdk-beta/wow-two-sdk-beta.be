using System.Collections.Concurrent;
using System.Diagnostics;
using WoD.Sdk.Beta.Be.Messaging.Buses;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>An event bus a test switches down and up, recording the message id of every publish that got through.</summary>
public sealed class ScriptedEventBus : IEventBus
{
    private readonly ConcurrentQueue<string?> _published = new();
    private readonly ConcurrentQueue<PublishCall> _calls = new();
    private int _attempted;

    /// <summary>Gets or sets whether publishing throws, as it does while the broker is unreachable.</summary>
    public bool Down { get; set; }

    /// <summary>Gets or sets a hook that runs inside each publish that is not down.</summary>
    public Func<Task>? OnPublish { get; set; }

    /// <summary>Gets how many publishes were attempted, failed or not.</summary>
    public int Attempted => _attempted;

    /// <summary>Gets the message ids that were published.</summary>
    public IReadOnlyCollection<string?> Published => _published;

    /// <summary>Gets what each publish that got through carried: its options and the trace it ran in.</summary>
    public IReadOnlyCollection<PublishCall> Calls => _calls;

    public async ValueTask PublishAsync<TEvent>(TEvent @event, PublishOptions? options = null, CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        Interlocked.Increment(ref _attempted);
        if (Down)
            throw new InvalidOperationException("broker down");

        if (OnPublish is { } hook)
            await hook();

        _published.Enqueue(options?.MessageId);
        _calls.Enqueue(new PublishCall(options, Activity.Current?.TraceId.ToHexString(), Activity.Current?.ParentSpanId.ToHexString()));
    }

    public ValueTask SendAsync<TEvent>(string destination, TEvent @event, SendOptions? options = null, CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
        => throw new NotSupportedException();
}

/// <summary>One publish that reached <see cref="ScriptedEventBus"/>: the options and the ambient activity's trace id and parent span id (null when no activity ran).</summary>
/// <param name="Options">The publish options.</param>
/// <param name="TraceId">The ambient trace id, hex.</param>
/// <param name="ParentSpanId">The ambient activity's parent span id, hex.</param>
public sealed record PublishCall(PublishOptions? Options, string? TraceId, string? ParentSpanId);
