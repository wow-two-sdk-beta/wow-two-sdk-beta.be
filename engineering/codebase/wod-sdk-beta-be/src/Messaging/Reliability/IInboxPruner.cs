namespace WoD.Sdk.Beta.Be.Messaging.Reliability;

/// <summary>Defines behavior that removes inbox rows older than the retention, so the dedupe table does not grow without bound.</summary>
public interface IInboxPruner
{
    /// <summary>Delete inbox rows whose <c>SeenAtUtc</c> is older than the retention, in batches; returns the rows removed.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    ValueTask<int> PruneAsync(CancellationToken cancellationToken);
}
