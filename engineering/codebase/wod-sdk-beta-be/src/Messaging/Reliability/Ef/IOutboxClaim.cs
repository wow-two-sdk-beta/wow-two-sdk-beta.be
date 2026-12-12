namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>A batch of claimed outbox rows and the lock that keeps other dispatchers off them until it is committed or disposed.</summary>
public interface IOutboxClaim : IAsyncDisposable
{
    /// <summary>The claimed rows, tracked by the claiming context.</summary>
    IReadOnlyList<OutboxMessageEntity> Rows { get; }

    /// <summary>Release the row locks after the dispatcher saved its changes. Disposing an uncommitted claim rolls it back.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task CommitAsync(CancellationToken cancellationToken);
}
