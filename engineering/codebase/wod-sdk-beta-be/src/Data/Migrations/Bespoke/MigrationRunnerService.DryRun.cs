using System.Data.Common;
using System.Diagnostics;
using Dapper;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <inheritdoc />
    /// <remarks>
    ///   - the history-table create and read share the rehearsal transaction, so a fresh database stays untouched
    ///   - the rehearsal stops at the first failure: the transaction is aborted from then on
    /// </remarks>
    public async Task<Result<MigrationDryRunReport>> DryRunPendingAsync(CancellationToken ct = default)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationDryRunReport>.Fail(malformed);

        return await RunLockedAsync(
            LockedVerbChecks.None,
            async (conn, waitMs) =>
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    return await RehearseAsync(conn, tx, source, ct);
                }
                finally
                {
                    // Always roll back: a dry run never commits schema or history.
                    await RollBackTransactionAsync(tx);
                }
            },
            ct, requireExtensions: true);
    }

    /// <summary>Runs every pending transactional migration and its history row inside the rehearsal transaction.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="tx">The rehearsal transaction, rolled back by the caller.</param>
    /// <param name="source">The scanned source migrations.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task<Result<MigrationDryRunReport>> RehearseAsync(
        DbConnection conn, DbTransaction tx, List<MigrationDescriptor> source, CancellationToken ct)
    {
        // A dry run's rename and claim roll back with its transaction, so neither is reported.
        if (await RenameFormerSetAsync(conn, tx, ct) is { } renameConflict)
            return Result<MigrationDryRunReport>.Fail(renameConflict);

        if ((await GuardSchemaAsync(conn, tx, DryRunAppliedBy, ct)).Conflict is { } claimed)
            return Result<MigrationDryRunReport>.Fail(claimed);

        await history.EnsureTableAsync(conn, tx, ct);
        var applied = await ReadAppliedAsync(conn, tx, source, backfill: false, ct);

        if (VerifyHistory(source, applied) is { } refused)
            return Result<MigrationDryRunReport>.Fail(refused);

        var pending = Pending(source, applied);
        if (VerifyPending(pending, applied) is { } refusedPending)
            return Result<MigrationDryRunReport>.Fail(refusedPending);

        if ((await MigrationSetSchemaResolver.ResolveAsync(dialect, _owners, conn, tx, pending, ct)).IsFailure(out var unresolved, out var runnable))
            return Result<MigrationDryRunReport>.Fail(unresolved);

        var notRehearsed = runnable.Where(m => m.NoTransaction).Select(m => m.Label).ToList();
        var succeeded = new List<string>();
        MigrationDryRunFailure? failure = null;

        foreach (var migration in runnable.Where(m => !m.NoTransaction))
        {
            try
            {
                await dialect.SetLockTimeoutAsync(conn, tx, migration.LockTimeout ?? options.LockTimeout, ct);
                var stopwatch = Stopwatch.StartNew();
                await conn.ExecuteAsync(new CommandDefinition(migration.ApplySql, transaction: tx, cancellationToken: ct));
                stopwatch.Stop();
                await history.RecordAsync(conn, tx, BuildEntry(migration, DryRunAppliedBy, stopwatch.ElapsedMilliseconds), ct);
                succeeded.Add(migration.Label);
            }
            catch (DbException error)
            {
                failure = new MigrationDryRunFailure
                {
                    Migration = migration.Label,
                    Error = error.Message,
                    SqlState = error.SqlState,
                    FollowsNotRehearsed = runnable.Any(m => m.NoTransaction && m.Ordinal < migration.Ordinal),
                };
                LogDryRunFailed(failure.Migration, failure.Error, JoinOrNone(succeeded));
                break;
            }
        }

        if (failure is null)
            LogDryRunPassed(succeeded.Count, runnable.Count, JoinOrNone(notRehearsed));

        return Result<MigrationDryRunReport>.Ok(new MigrationDryRunReport
        {
            WouldApply = runnable.Select(m => m.Label).ToList(),
            Succeeded = succeeded,
            NotRehearsed = notRehearsed,
            Failure = failure,
        });
    }
}
