namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Represents one notification payload: the signal and the process that sent it.</summary>
/// <param name="Origin">The sender's <see cref="PersonOperationRelayOrigin.Id"/>.</param>
/// <param name="Signal">The signal the sender heard.</param>
internal sealed record PersonOperationRelayEnvelope(Guid Origin, PersonOperationSignal Signal);
