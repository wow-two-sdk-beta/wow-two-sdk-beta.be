namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Identifies this process among the replicas on one channel, so a host recognises the notification it sent itself.</summary>
internal sealed class PersonOperationRelayOrigin
{
    /// <summary>Gets this process's id, new at every start.</summary>
    public Guid Id { get; } = Guid.NewGuid();
}
