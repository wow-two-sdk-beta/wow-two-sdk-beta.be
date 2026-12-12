namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations;

/// <summary>Carries a person-operation signal to the other replicas.</summary>
/// <remarks>The tracker has already applied the signal here; a relay sends it on and a failure reaches the caller, so an at-least-once sender retries it.</remarks>
public interface IPersonOperationSignalRelay
{
    /// <summary>Delivers <paramref name="signal"/> to every other replica, which applies it with <see cref="IPersonOperationTracker.ApplyRelayed"/>.</summary>
    /// <param name="signal">The signal the tracker heard here.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    ValueTask SendAsync(PersonOperationSignal signal, CancellationToken cancellationToken = default);
}
