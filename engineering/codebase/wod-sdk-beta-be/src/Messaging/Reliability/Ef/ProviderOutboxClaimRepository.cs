using Microsoft.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>The default claim: the <c>SKIP LOCKED</c> claim where the context's provider is Postgres, the unlocked poll anywhere else.</summary>
internal sealed class ProviderOutboxClaimRepository : IOutboxClaimRepository
{
    private readonly PostgresSkipLockedOutboxClaimRepository _postgres = new();
    private readonly UnlockedOutboxClaimRepository _unlocked = new();

    public Task<IOutboxClaim> ClaimPendingAsync(DbContext context, int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return (context.Database.IsNpgsql() ? (IOutboxClaimRepository)_postgres : _unlocked).ClaimPendingAsync(context, batchSize, now, cancellationToken);
    }
}
