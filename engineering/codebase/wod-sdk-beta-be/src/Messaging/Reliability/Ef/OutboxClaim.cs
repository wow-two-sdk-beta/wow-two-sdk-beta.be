using Microsoft.EntityFrameworkCore.Storage;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>The claim both repositories return: the rows, and the transaction holding their locks when the repository took any.</summary>
internal sealed class OutboxClaim(IReadOnlyList<OutboxMessageEntity> rows, IDbContextTransaction? transaction = null) : IOutboxClaim
{
    public IReadOnlyList<OutboxMessageEntity> Rows => rows;

    public Task CommitAsync(CancellationToken cancellationToken) => transaction is null ? Task.CompletedTask : transaction.CommitAsync(cancellationToken);

    public ValueTask DisposeAsync() => transaction is null ? ValueTask.CompletedTask : transaction.DisposeAsync();
}
