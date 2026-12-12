using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>
/// Accesses due outbox rows through PostgreSQL's multi-instance claim strategy. Claims the oldest due rows with
/// <c>SELECT … FOR UPDATE SKIP LOCKED</c> inside a transaction it opens on the context, so concurrent dispatchers
/// skip each other's locked rows — every pending row is claimed by exactly one instance (no double-dispatch, no lost row).
/// </summary>
/// <remarks>
///   - the table, schema and column names come from the context's EF model, so any naming convention or schema works
///   - the claim owns the transaction; the dispatcher commits it after saving its row changes
///   - the dispatcher runs claim, publish and save as one unit inside the context's execution strategy
/// </remarks>
public sealed class PostgresSkipLockedOutboxClaimRepository : IOutboxClaimRepository
{
    /// <inheritdoc />
    public async Task<IOutboxClaim> ClaimPendingAsync(DbContext context, int batchSize, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var sql = BuildClaimSql(context);
        var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        List<OutboxMessageEntity> pending;
        try
        {
            // Call the relational extension explicitly: the mono-lib also references EF Cosmos, which declares a rival FromSqlRaw.
            pending = await RelationalQueryableExtensions
                .FromSqlRaw(context.Set<OutboxMessageEntity>(), sql, now, batchSize)
                .ToListAsync(cancellationToken);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }

        if (pending.Count == 0)
        {
            // Nothing claimed — release the (read-only) transaction now.
            await transaction.DisposeAsync();
            return new OutboxClaim(pending);
        }

        return new OutboxClaim(pending, transaction);
    }

    // {0} is the claim time and {1} the batch size; identifiers are quoted from the model, never written as literals.
    private static string BuildClaimSql(DbContext context)
    {
        var entityType = context.Model.FindEntityType(typeof(OutboxMessageEntity))
            ?? throw new InvalidOperationException("The context does not map OutboxMessageEntity; call ApplyOutboxModel() in OnModelCreating.");
        var table = entityType.GetTableName() ?? throw new InvalidOperationException("OutboxMessageEntity is not mapped to a table.");
        var store = StoreObjectIdentifier.Table(table, entityType.GetSchema());

        string Column(string property) => Quote(
            entityType.FindProperty(property)?.GetColumnName(store)
            ?? throw new InvalidOperationException($"OutboxMessageEntity.{property} is not mapped to a column."));

        var qualified = entityType.GetSchema() is { Length: > 0 } schema ? $"{Quote(schema)}.{Quote(table)}" : Quote(table);
        var next = Column(nameof(OutboxMessageEntity.NextAttemptOnUtc));
        return $"SELECT * FROM {qualified} " +
               $"WHERE {Column(nameof(OutboxMessageEntity.ProcessedOnUtc))} IS NULL AND ({next} IS NULL OR {next} <= {{0}}) " +
               $"ORDER BY {Column(nameof(OutboxMessageEntity.OccurredOnUtc))} " +
               "FOR UPDATE SKIP LOCKED LIMIT {1}";
    }

    // Double-quote for Postgres, and double the braces so FromSqlRaw's format pass leaves the name alone.
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"").Replace("{", "{{").Replace("}", "}}") + "\"";
}
