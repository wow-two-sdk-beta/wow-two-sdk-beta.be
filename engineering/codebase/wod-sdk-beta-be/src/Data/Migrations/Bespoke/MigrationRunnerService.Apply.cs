using System.Data.Common;
using System.Diagnostics;
using Dapper;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<string>>> ApplyPendingAsync(string appliedBy, CancellationToken ct = default) =>
        (await ApplyAsync(appliedBy, ct)).Map<IReadOnlyList<string>>(report => report.Labels.Select(label => label.Label).ToList());

    /// <inheritdoc />
    /// <remarks>
    ///   - <see cref="MigrationTransactionScope.Batch"/> commits consecutive transactional migrations together; a failure rolls back the batch
    ///   - a no-transaction script commits the batch before it, runs bare, then a new batch starts
    ///   - every script runs under <c>lock_timeout</c>; a batch whose table lock times out runs again, at most <see cref="MigrationOptions.LockAttempts"/> times
    ///   - before and after a failed no-transaction script, the invalid indexes it names (or any new one on a table it names) are dropped, so a retry never skips one with <c>IF NOT EXISTS</c>; a script that ends with one still invalid is not recorded
    ///   - a crash between a no-transaction script and its history row leaves it applied but unrecorded; the next run re-executes it, so it must be idempotent
    /// </remarks>
    public async Task<Result<MigrationOperationReport>> ApplyAsync(string appliedBy, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appliedBy);
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationOperationReport>.Fail(malformed);

        return await RunLockedAsync(
            LockedVerbChecks.ClaimFor(appliedBy),
            async (conn, waitMs) =>
            {
                await history.EnsureTableAsync(conn, null, ct);
                var applied = await ReadAppliedAsync(conn, null, source, backfill: true, ct);

                if (VerifyHistory(source, applied) is { } refused)
                    return Result<MigrationOperationReport>.Fail(refused);

                var pending = Pending(source, applied);
                if (VerifyPending(pending, applied) is { } refusedPending)
                    return Result<MigrationOperationReport>.Fail(refusedPending);

                if (pending.Count == 0)
                {
                    LogUpToDate(applied.Count);
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });
                }

                if ((await MigrationSetSchemaResolver.ResolveAsync(dialect, _owners, conn, null, pending, ct)).IsFailure(out var unresolved, out var runnable))
                    return Result<MigrationOperationReport>.Fail(unresolved);

                var committed = new List<MigrationDescriptor>();
                var inFlight = new List<MigrationDescriptor>();
                foreach (var unit in SplitIntoUnits(runnable))
                {
                    bool done;
                    try
                    {
                        done = await RetryOnLockAsync(
                            () => unit is [{ NoTransaction: true } bare]
                                ? ApplyBareAsync(conn, bare, appliedBy, inFlight, ct)
                                : ApplyTransactionalAsync(conn, unit, appliedBy, inFlight, ct),
                            unit[0].Label, ct);
                    }
                    catch (Exception failure) when (!ct.IsCancellationRequested && MigrationRunFailures.IsRunFailure(failure))
                    {
                        var committedLabels = committed.Select(m => m.Label).ToList();
                        LogUnitFailure(failure, unit, inFlight, committedLabels, runnable);
                        return Result<MigrationOperationReport>.Fail(ScriptFailure(failure, FailedOf(unit, inFlight), committedLabels));
                    }

                    if (!done)
                    {
                        return Result<MigrationOperationReport>.Fail(Busy(
                            $"a table lock {unit[0].Label} needs stayed taken through {options.LockAttempts} attempts; committed before it: {JoinOrNone(committed.Select(m => m.Label))}",
                            waitMs));
                    }

                    committed.AddRange(unit);
                }

                return Result<MigrationOperationReport>.Ok(new MigrationOperationReport
                {
                    Labels = committed.Select(MigrationLabel.Of).ToList(),
                    Changed = committed.Count > 0,
                    LockWaitMs = waitMs,
                });
            },
            ct, requireExtensions: true);
    }

    /// <summary>Splits pending migrations into commit units: transactional batches and single no-transaction scripts.</summary>
    /// <param name="pending">The pending migrations, ordered by ordinal.</param>
    /// <remarks>Under <see cref="MigrationTransactionScope.PerMigration"/> every transactional migration is its own unit.</remarks>
    private List<IReadOnlyList<MigrationDescriptor>> SplitIntoUnits(IReadOnlyList<MigrationDescriptor> pending)
    {
        var units = new List<IReadOnlyList<MigrationDescriptor>>();
        var batch = new List<MigrationDescriptor>();
        foreach (var migration in pending)
        {
            if (migration.NoTransaction)
            {
                // A bare script cannot join a transaction, so it closes the batch before it.
                if (batch.Count > 0)
                    units.Add(batch);
                batch = [];
                units.Add([migration]);
                continue;
            }

            batch.Add(migration);
            if (options.TransactionScope == MigrationTransactionScope.PerMigration)
            {
                units.Add(batch);
                batch = [];
            }
        }

        if (batch.Count > 0)
            units.Add(batch);
        return units;
    }

    /// <summary>Applies a unit of transactional migrations and their history rows in one transaction, each script under its lock timeout.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="unit">The migrations committed together.</param>
    /// <param name="appliedBy">The host stamp recorded on each row.</param>
    /// <param name="inFlight">Receives each migration as it starts, so a failure can name what rolled back.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task ApplyTransactionalAsync(
        DbConnection conn, IReadOnlyList<MigrationDescriptor> unit, string appliedBy, List<MigrationDescriptor> inFlight, CancellationToken ct)
    {
        inFlight.Clear();
        var elapsed = new List<long>(unit.Count);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            foreach (var migration in unit)
            {
                inFlight.Add(migration);
                await dialect.SetLockTimeoutAsync(conn, tx, migration.LockTimeout ?? options.LockTimeout, ct);
                var stopwatch = Stopwatch.StartNew();
                await conn.ExecuteAsync(new CommandDefinition(migration.ApplySql, transaction: tx, cancellationToken: ct));
                stopwatch.Stop();
                await history.RecordAsync(conn, tx, BuildEntry(migration, appliedBy, stopwatch.ElapsedMilliseconds), ct);
                elapsed.Add(stopwatch.ElapsedMilliseconds);
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await RollBackTransactionAsync(tx);
            throw;
        }

        // Report each migration only after its batch commits.
        for (var i = 0; i < unit.Count; i++)
            LogApplied(unit[i].Label, elapsed[i]);
    }

    /// <summary>Applies one no-transaction migration statement by statement under a session lock timeout, then records it in a separate statement.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="migration">The no-transaction migration, e.g. <c>CREATE INDEX CONCURRENTLY</c>.</param>
    /// <param name="appliedBy">The host stamp recorded on the row.</param>
    /// <param name="inFlight">Receives the migration as it starts, so a failure can name it.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task ApplyBareAsync(
        DbConnection conn, MigrationDescriptor migration, string appliedBy, List<MigrationDescriptor> inFlight, CancellationToken ct)
    {
        inFlight.Clear();
        inFlight.Add(migration);
        var stopwatch = Stopwatch.StartNew();

        await dialect.SetLockTimeoutAsync(conn, null, migration.LockTimeout ?? options.LockTimeout, ct);
        try
        {
            // A failed concurrent build leaves an invalid index that IF NOT EXISTS would skip, so clear the script's own first.
            var invalidBefore = await dialect.FindInvalidIndexesAsync(conn, ct);
            await DropInvalidIndexesAsync(conn, MigrationInvalidIndexes.Named(invalidBefore, migration.ApplySql), ct);

            try
            {
                await RunBareStatementsAsync(conn, migration.ApplySql, ct);
            }
            catch
            {
                await DropLeftoverIndexesQuietlyAsync(conn, invalidBefore, migration.ApplySql);
                throw;
            }

            // Never record a migration whose own index is still unusable.
            if (MigrationInvalidIndexes.Named(await dialect.FindInvalidIndexesAsync(conn, ct), migration.ApplySql) is { Count: > 0 } remaining)
            {
                throw new InvalidOperationException(
                    $"Migration {migration.Label} left invalid indexes ({string.Join(", ", remaining.Select(index => $"{index.Schema}.{index.Name}"))}); not recorded. Drop them and run again.");
            }
        }
        finally
        {
            await ResetLockTimeoutAsync(conn);
        }

        stopwatch.Stop();
        await history.RecordAsync(conn, null, BuildEntry(migration, appliedBy, stopwatch.ElapsedMilliseconds), ct);
        LogApplied(migration.Label, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>Runs a script statement by statement outside a transaction, so a concurrent index build or <c>ALTER TYPE</c> is allowed.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="script">The script to split and run.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task RunBareStatementsAsync(DbConnection conn, string script, CancellationToken ct)
    {
        foreach (var statement in statementParser.Parse(script))
            await conn.ExecuteAsync(new CommandDefinition(statement, cancellationToken: ct));
    }

    /// <summary>Drops invalid indexes; a lock timeout propagates, so the unit retries like any other lock wait.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="indexes">The indexes to drop.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task DropInvalidIndexesAsync(DbConnection conn, IReadOnlyList<MigrationInvalidIndex> indexes, CancellationToken ct)
    {
        foreach (var index in indexes)
        {
            await dialect.DropInvalidIndexAsync(conn, index, ct);
            LogInvalidIndexDropped(index.Schema, index.Name);
        }
    }

    /// <summary>Drops what a failed bare script left behind without masking its failure; the next attempt drops again what this could not.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="before">The invalid indexes that existed before the attempt.</param>
    /// <param name="script">The script that failed.</param>
    private async Task DropLeftoverIndexesQuietlyAsync(DbConnection conn, IReadOnlyList<MigrationInvalidIndex> before, string script)
    {
        try
        {
            var now = await dialect.FindInvalidIndexesAsync(conn, CancellationToken.None);
            await DropInvalidIndexesAsync(conn, MigrationInvalidIndexes.LeftBy(now, before, script), CancellationToken.None);
        }
        catch (DbException cleanupFailure)
        {
            LogRollbackFailed(cleanupFailure);
        }
    }

    /// <summary>Runs a unit of work, running it again after a lock timeout, at most <see cref="MigrationOptions.LockAttempts"/> times.</summary>
    /// <param name="unit">The work; it must roll its own transaction back before it throws.</param>
    /// <param name="label">The first migration or seed of the unit, for the log.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <returns>Whether the unit ran; false when every attempt met a held table lock.</returns>
    private async Task<bool> RetryOnLockAsync(Func<Task> unit, string label, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await unit();
                return true;
            }
            catch (DbException failure) when (dialect.IsLockNotAvailable(failure))
            {
                if (attempt >= options.LockAttempts)
                {
                    LogLockGivenUp(label, attempt);
                    return false;
                }

                LogLockRetry(label, attempt, options.LockAttempts);
                await Task.Delay(options.LockRetryDelay * attempt, ct);
            }
        }
    }

    /// <summary>Rolls back a failed or rehearsal transaction without masking an earlier failure.</summary>
    /// <param name="tx">The transaction to roll back.</param>
    private async Task RollBackTransactionAsync(DbTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch (DbException rollbackFailure)
        {
            LogRollbackFailed(rollbackFailure);
        }
        catch (InvalidOperationException rollbackFailure)
        {
            LogRollbackFailed(rollbackFailure);
        }
    }

    /// <summary>Logs which migrations a failed unit rolled back, which stay committed, and which never ran.</summary>
    /// <param name="failure">The exception that stopped the unit.</param>
    /// <param name="unit">The unit that failed.</param>
    /// <param name="inFlight">The unit's migrations that started, the failing one last.</param>
    /// <param name="committed">The labels committed earlier in this run.</param>
    /// <param name="pending">Every pending migration of this run, ordered by ordinal.</param>
    private void LogUnitFailure(
        Exception failure, IReadOnlyList<MigrationDescriptor> unit, List<MigrationDescriptor> inFlight,
        List<string> committed, IReadOnlyList<MigrationDescriptor> pending)
    {
        var failed = FailedOf(unit, inFlight);
        var committedLabels = JoinOrNone(committed);
        var notAttempted = JoinOrNone(pending.Where(m => m.Ordinal > failed.Ordinal).Select(m => m.Label));

        if (failed.NoTransaction)
            LogBareFailure(failure, failed.Label, committedLabels, notAttempted);
        else
            LogBatchRolledBack(failure, failed.Label, JoinOrNone(inFlight.Select(m => m.Label)), committedLabels, notAttempted);
    }

    /// <summary>Names the migration a failed unit stopped at.</summary>
    /// <param name="unit">The unit that failed.</param>
    /// <param name="inFlight">The unit's migrations that started, the failing one last.</param>
    private static MigrationDescriptor FailedOf(IReadOnlyList<MigrationDescriptor> unit, List<MigrationDescriptor> inFlight) =>
        inFlight.Count > 0 ? inFlight[^1] : unit[0];

    /// <summary>Builds the failed result a script failure returns: the failed label, the provider's SQLSTATE when it has one, and what stays committed.</summary>
    /// <param name="failure">The exception that stopped the unit.</param>
    /// <param name="failed">The migration the unit stopped at.</param>
    /// <param name="committed">The labels committed earlier in this run.</param>
    private static AppError ScriptFailure(Exception failure, MigrationDescriptor failed, List<string> committed) => AppError.Of(
        AppErrorType.Unexpected,
        $"{failed.Label} failed: {failure.Message}",
        new Dictionary<string, object?>
        {
            ["sqlState"] = (failure as DbException)?.SqlState,
            [MigrationConstants.ScriptFailedMetadataKey] = failed.Label,
            ["committed"] = JoinOrNone(committed),
        });

    /// <summary>Joins labels for a log line, or returns <c>none</c> when there are none.</summary>
    /// <param name="labels">The labels to join.</param>
    private static string JoinOrNone(IEnumerable<string> labels)
    {
        var joined = string.Join(", ", labels);
        return joined.Length == 0 ? "none" : joined;
    }
}
