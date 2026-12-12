using Microsoft.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>
/// Defines strategy for claiming the next batch of due outbox rows — the seam that lets multi-instance dispatch lock the
/// rows it claims without changing the dispatcher. The default picks per provider: Postgres claims with
/// <c>FOR UPDATE SKIP LOCKED</c>, any other provider polls without locking (single-instance safe).
/// </summary>
public interface IOutboxClaimRepository
{
    /// <summary>Claim up to <paramref name="batchSize"/> pending rows that are due at <paramref name="now"/> for this dispatcher to process.</summary>
    /// <param name="context">The outbox DbContext.</param>
    /// <param name="batchSize">Maximum rows to claim.</param>
    /// <param name="now">The time the batch is claimed at; a row whose next-attempt time is later is not due.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The claim; the dispatcher saves its row changes, then commits and disposes it.</returns>
    Task<IOutboxClaim> ClaimPendingAsync(DbContext context, int batchSize, DateTimeOffset now, CancellationToken cancellationToken);
}
