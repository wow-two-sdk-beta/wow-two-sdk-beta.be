namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations;

/// <summary>
/// Defines the record of person-bound operations running in this process, and the signals that reach them. One tracker per
/// host: a signal applies here first, then an <see cref="IPersonOperationSignalRelay"/> carries it to the other replicas,
/// which apply it with <see cref="ApplyRelayed"/>.
/// </summary>
public interface IPersonOperationTracker
{
    /// <summary>
    /// Starts tracking an operation. A signal still remembered that matches it applies here, so the returned lease is
    /// already cancelled when the person's session ended or their access went before the work began.
    /// </summary>
    /// <param name="declaration">The operation and its reactions.</param>
    /// <param name="cancellationToken">The caller's token; it cancels the lease as well.</param>
    /// <returns>The lease; dispose it when the work ends.</returns>
    PersonOperationLease Begin(PersonOperationDeclaration declaration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signals a session's end here, then relays it to every other replica: cancels operations tied to
    /// <paramref name="sessionId"/> unless they declared <see cref="PersonOperationReaction.Continue"/>, and operations of
    /// <paramref name="subject"/> tied to no session that declared <see cref="PersonOperationReaction.Cancel"/>.
    /// </summary>
    /// <param name="sessionId">The session that ended.</param>
    /// <param name="subject">The person it belonged to.</param>
    /// <param name="cancellationToken">Cancels the relay; the local cancel has happened by then.</param>
    /// <returns>How many operations this signal cancelled here, not on the other replicas.</returns>
    /// <exception cref="Exception">The relay failed; the local cancel stands, and sending the signal again cancels nothing new.</exception>
    ValueTask<int> SessionEndedAsync(string sessionId, string subject, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signals lost access here, then relays it: cancels operations of <paramref name="subject"/> in
    /// <paramref name="organizationId"/>, or with no organization, unless they declared <see cref="PersonOperationReaction.Continue"/>.
    /// </summary>
    /// <param name="subject">The person who lost access.</param>
    /// <param name="organizationId">The organization they lost it in.</param>
    /// <param name="cancellationToken">Cancels the relay; the local cancel has happened by then.</param>
    /// <returns>How many operations this signal cancelled here, not on the other replicas.</returns>
    /// <exception cref="Exception">The relay failed; the local cancel stands, and sending the signal again cancels nothing new.</exception>
    ValueTask<int> AccessLostAsync(string subject, string organizationId, CancellationToken cancellationToken = default);

    /// <summary>Applies a signal another replica relayed; it is remembered like a local one and never relayed again.</summary>
    /// <param name="signal">The signal the other replica heard.</param>
    /// <returns>How many operations it cancelled here.</returns>
    /// <exception cref="ArgumentException">The signal has an unknown reason, a blank subject, or lacks the session or organization its reason needs.</exception>
    int ApplyRelayed(PersonOperationSignal signal);
}
