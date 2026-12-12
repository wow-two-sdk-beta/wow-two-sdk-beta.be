using Microsoft.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>EF-backed <see cref="IInboxPruner"/>: deletes rows older than <see cref="EfInboxOptions.Retention"/>, oldest first, one batch per statement.</summary>
/// <typeparam name="TContext">The application's DbContext.</typeparam>
internal sealed class EfInboxPruner<TContext>(TContext context, TimeProvider timeProvider, EfInboxOptions options) : IInboxPruner
    where TContext : DbContext
{
    public async ValueTask<int> PruneAsync(CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - options.Retention;
        var batch = options.PruneBatchSize;
        var total = 0;
        int deleted;
        do
        {
            deleted = await context.Set<InboxMessageEntity>()
                .Where(row => row.SeenAtUtc < cutoff)
                .OrderBy(row => row.SeenAtUtc)
                .Take(batch)
                .ExecuteDeleteAsync(cancellationToken);
            total += deleted;
        }
        while (deleted >= batch && !cancellationToken.IsCancellationRequested);

        return total;
    }
}
