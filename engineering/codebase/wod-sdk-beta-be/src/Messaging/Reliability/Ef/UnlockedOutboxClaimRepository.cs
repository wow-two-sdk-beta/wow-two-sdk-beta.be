using Microsoft.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>Claim strategy that polls oldest-first without locking. Single-instance safe; the default on any provider but Postgres.</summary>
public sealed class UnlockedOutboxClaimRepository : IOutboxClaimRepository
{
    /// <inheritdoc />
    public async Task<IOutboxClaim> ClaimPendingAsync(DbContext context, int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var rows = await context.Set<OutboxMessageEntity>()
            .Where(message => message.ProcessedOnUtc == null && (message.NextAttemptOnUtc == null || message.NextAttemptOnUtc <= now))
            .OrderBy(message => message.OccurredOnUtc)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
        return new OutboxClaim(rows);
    }
}
