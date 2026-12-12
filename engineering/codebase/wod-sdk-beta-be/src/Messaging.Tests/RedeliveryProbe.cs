using System.Collections.Concurrent;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>Records the message ids the probe handler saw, so a test can compare deliveries.</summary>
public sealed class RedeliveryProbe
{
    private readonly ConcurrentQueue<string> _ids = new();

    /// <summary>Gets the message ids in delivery order.</summary>
    public IReadOnlyCollection<string> Ids => _ids;

    /// <summary>Records one delivery.</summary>
    /// <param name="messageId">The delivery's message id.</param>
    public void Record(string messageId) => _ids.Enqueue(messageId);
}
