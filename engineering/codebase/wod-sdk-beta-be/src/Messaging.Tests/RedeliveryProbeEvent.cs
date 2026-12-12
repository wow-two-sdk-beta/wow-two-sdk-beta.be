using WoD.Sdk.Beta.Be.Messaging;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>An event whose handler records the message id of every delivery and then fails.</summary>
public sealed record RedeliveryProbeEvent : IEvent
{
    /// <summary>Gets the event's payload value.</summary>
    public required string Value { get; init; }
}
