namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>Records the message id of each delivery, then throws.</summary>
public sealed class RedeliveryProbeHandler(RedeliveryProbe probe) : IEventHandler<RedeliveryProbeEvent>
{
    public ValueTask HandleAsync(EventContext<RedeliveryProbeEvent> context, CancellationToken cancellationToken)
    {
        probe.Record(context.MessageId);
        throw new InvalidOperationException("probe failure");
    }
}
