using System.Data.Common;
using System.Globalization;
using Dapper;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<string>>> RollbackAsync(int? targetOrdinal = null, CancellationToken ct = default) =>
        (await RollBackAboveAsync(targetOrdinal, ct)).Map<IReadOnlyList<string>>(report => report.Labels.Select(label => label.Label).ToList());

    /// <inheritdoc />
    public Task<Result<MigrationOperationReport>> RollbackToAsync(int targetOrdinal, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(targetOrdinal);
        return RollBackAboveAsync(targetOrdinal, ct);
    }

    /// <summary>Runs <c>Rollback.sql</c> for every applied migration above the target, or only the latest, and records one event.</summary>
    /// <param name="targetOrdinal">The level to return to, or null to roll back only the latest migration.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task<Result<MigrationOperationReport>> RollBackAboveAsync(int? targetOrdinal, CancellationToken ct)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationOperationReport>.Fail(malformed);

        var byOrdinal = source.ToDictionary(m => m.Ordinal);

        return await RunLockedAsync(
            LockedVerbChecks.All,
            async (conn, waitMs) =>
            {
                if (!await history.ExistsAsync(conn, null, ct))
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });

                var applied = (await history.GetAppliedAsync(conn, null, ct)).OrderByDescending(a => a.Ordinal).ToList();

                // Roll back everything strictly above the target, or just the single latest when no target is given.
                var rows = targetOrdinal is { } target ? applied.Where(a => a.Ordinal > target).ToList() : applied.Take(1).ToList();
                if (rows.Count == 0)
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });

                // Refuse before any script, so a rollback never stops halfway on a missing source.
                if (rows.FirstOrDefault(row => !byOrdinal.ContainsKey(row.Ordinal)) is { } orphan)
                {
                    return Result<MigrationOperationReport>.Fail(AppErrorFactory.NotFound(
                        $"No migration source for {orphan.Label}; cannot roll back. Use forget for rows this image lacks."));
                }

                if ((await MigrationSetSchemaResolver.ResolveAsync(dialect, _owners, conn, null, rows.Select(row => byOrdinal[row.Ordinal]).ToList(), ct))
                    .IsFailure(out var unresolved, out var toRollback))
                    return Result<MigrationOperationReport>.Fail(unresolved);

                var done = new List<MigrationDescriptor>();
                var detail = targetOrdinal is { } to ? $"to {to.ToString("D3", CultureInfo.InvariantCulture)}" : "latest";
                try
                {
                    foreach (var migration in toRollback)
                    {
                        var ran = await RetryOnLockAsync(() => RollBackOneAsync(conn, migration, ct), migration.Label, ct);
                        if (!ran)
                        {
                            await RecordEventQuietlyAsync(conn, MigrationEventVerbs.Rollback, done, detail + ", stopped busy");
                            return Result<MigrationOperationReport>.Fail(Busy(
                                $"a table lock {migration.Label}'s rollback needs stayed taken through {options.LockAttempts} attempts", waitMs));
                        }

                        done.Add(migration);
                        LogRolledBack(migration.Label);
                    }
                }
                catch
                {
                    await RecordEventQuietlyAsync(conn, MigrationEventVerbs.Rollback, done, detail + ", stopped by a failure");
                    throw;
                }

                await _events.RecordAsync(conn, null, MigrationEventVerbs.Rollback, done.Select(m => m.Ordinal), detail, ct);
                return Result<MigrationOperationReport>.Ok(new MigrationOperationReport
                {
                    Labels = done.Select(MigrationLabel.Of).ToList(),
                    Changed = true,
                    LockWaitMs = waitMs,
                });
            },
            ct);
    }

    /// <summary>Runs one migration's Rollback script and deletes its row under its lock timeout: in one transaction, or bare for a no-transaction migration.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="migration">The migration to roll back.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task RollBackOneAsync(DbConnection conn, MigrationDescriptor migration, CancellationToken ct)
    {
        if (migration.NoTransaction)
        {
            await RollBackBareAsync(conn, migration, ct);
            return;
        }

        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await dialect.SetLockTimeoutAsync(conn, tx, migration.LockTimeout ?? options.LockTimeout, ct);
            await conn.ExecuteAsync(new CommandDefinition(migration.RollbackSql, transaction: tx, cancellationToken: ct));
            await history.RemoveAsync(conn, tx, migration.Ordinal, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await RollBackTransactionAsync(tx);
            throw;
        }
    }

    /// <summary>Runs a no-transaction migration's Rollback script statement by statement, then deletes its row in a separate statement.</summary>
    /// <remarks>A crash between the two leaves the script rolled back and the row recorded, so a bare Rollback script must be idempotent too.</remarks>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="migration">The no-transaction migration to roll back, e.g. one that built <c>CREATE INDEX CONCURRENTLY</c>.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task RollBackBareAsync(DbConnection conn, MigrationDescriptor migration, CancellationToken ct)
    {
        await dialect.SetLockTimeoutAsync(conn, null, migration.LockTimeout ?? options.LockTimeout, ct);
        try
        {
            await RunBareStatementsAsync(conn, migration.RollbackSql, ct);
        }
        finally
        {
            await ResetLockTimeoutAsync(conn);
        }

        await history.RemoveAsync(conn, null, migration.Ordinal, ct);
    }

    /// <inheritdoc />
    /// <remarks>A row's kind is the recorded one, else the kind of the source file the image carries; a row with neither counts as unsafe.</remarks>
    public async Task<Result<MigrationOperationReport>> ForgetAboveAsync(int aboveOrdinal, bool force = false, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(aboveOrdinal);
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationOperationReport>.Fail(malformed);

        return await RunLockedAsync(
            LockedVerbChecks.All,
            async (conn, waitMs) =>
            {
                if (!await history.ExistsAsync(conn, null, ct))
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });

                var applied = await ReadAppliedAsync(conn, null, source, backfill: false, ct);
                var rows = applied.Where(row => row.Ordinal > aboveOrdinal).ToList();
                if (rows.Count == 0)
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });

                var unsafeRows = rows.Where(row => MigrationCompatibility.Parse(row.Kind) != MigrationKind.Expand).ToList();
                if (unsafeRows.Count > 0 && !force)
                {
                    return Result<MigrationOperationReport>.Fail(AppError.Of(
                        AppErrorType.Conflict,
                        $"Set '{options.SetName}': forgetting {string.Join(", ", unsafeRows.Select(Describe))} would hide a contract or a row of unknown kind; " +
                        "confirm with force to forget them anyway.",
                        new Dictionary<string, object?> { ["unsafe"] = unsafeRows.Select(row => row.Ordinal).ToList() }));
                }

                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    foreach (var row in rows)
                        await history.RemoveAsync(conn, tx, row.Ordinal, ct);
                    await _events.RecordAsync(conn, tx, MigrationEventVerbs.Forget, rows.Select(row => row.Ordinal),
                        $"above {aboveOrdinal.ToString("D3", CultureInfo.InvariantCulture)}{(unsafeRows.Count > 0 ? ", forced" : "")}", ct);
                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await RollBackTransactionAsync(tx);
                    throw;
                }

                LogForgot(options.SetName, JoinOrNone(rows.Select(row => row.Label)));
                return Result<MigrationOperationReport>.Ok(new MigrationOperationReport
                {
                    Labels = rows.Select(MigrationLabel.Of).ToList(),
                    Changed = true,
                    LockWaitMs = waitMs,
                });
            },
            ct);

        static string Describe(MigrationHistoryEntry row) => $"{row.Label} ({row.Kind ?? "no kind"})";
    }

    /// <inheritdoc />
    public async Task<Result<MigrationOperationReport>> RepairChecksumsAsync(CancellationToken ct = default)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationOperationReport>.Fail(malformed);

        var byOrdinal = source.ToDictionary(m => m.Ordinal);

        return await RunLockedAsync(
            LockedVerbChecks.All,
            async (conn, waitMs) =>
            {
                if (!await history.ExistsAsync(conn, null, ct))
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });

                // Re-record only the rows whose source checksum has drifted.
                var drifted = MigrationDrift.Find(byOrdinal, await history.GetAppliedAsync(conn, null, ct)).Select(row => byOrdinal[row.Ordinal]).ToList();
                if (drifted.Count == 0)
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });

                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    foreach (var migration in drifted)
                        await history.UpdateChecksumAsync(conn, tx, migration.Ordinal, migration.Checksum, ct);
                    await _events.RecordAsync(conn, tx, MigrationEventVerbs.Repair, drifted.Select(m => m.Ordinal), detail: null, ct);
                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await RollBackTransactionAsync(tx);
                    throw;
                }

                return Result<MigrationOperationReport>.Ok(new MigrationOperationReport
                {
                    Labels = drifted.Select(MigrationLabel.Of).ToList(),
                    Changed = true,
                    LockWaitMs = waitMs,
                });
            },
            ct);
    }
}
