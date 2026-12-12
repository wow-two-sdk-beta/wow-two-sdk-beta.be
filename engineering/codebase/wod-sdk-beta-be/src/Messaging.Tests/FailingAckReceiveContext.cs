using WoD.Sdk.Beta.Be.Messaging.Models;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>A receive context whose acknowledge fails, as when the channel closed or the broker lock was lost, counting dead-letters.</summary>
public sealed class FailingAckReceiveContext(EventEnvelopeModel envelope) : ReceiveContext
{
    private int _deadLettered;

    /// <summary>Gets how many times the pipeline dead-lettered the message.</summary>
    public int DeadLettered => _deadLettered;

    public override EventEnvelopeModel Envelope => envelope;

    public override ValueTask AcknowledgeAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("channel closed");

    public override ValueTask DeadLetterAsync(string reason, Exception? exception, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _deadLettered);
        return ValueTask.CompletedTask;
    }
}
