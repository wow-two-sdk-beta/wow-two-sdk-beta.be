namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations;

/// <summary>Relays nothing: a host with one replica needs no other replica to hear the signal.</summary>
internal sealed class NoPersonOperationSignalRelay : IPersonOperationSignalRelay
{
    /// <inheritdoc />
    public ValueTask SendAsync(PersonOperationSignal signal, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
