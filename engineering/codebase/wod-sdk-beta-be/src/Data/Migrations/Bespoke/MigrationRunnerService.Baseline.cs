using System.Data.Common;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <inheritdoc />
    public async Task<Result<MigrationOperationReport>> BaselineToAsync(int? throughOrdinal = null, CancellationToken ct = default)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationOperationReport>.Fail(malformed);

        if (throughOrdinal is { } through && source.All(m => m.Ordinal != through))
        {
            return Result<MigrationOperationReport>.Fail(AppErrorFactory.Validation(
                $"Set '{options.SetName}' has no migration {through:D3} in its source; a baseline stops at a source migration."));
        }

        var adopted = source.Where(m => throughOrdinal is not { } last || m.Ordinal <= last).ToList();

        return await RunLockedAsync(
            LockedVerbChecks.RenameOnly,
            async (conn, waitMs) =>
            {
                // The claim, the history table, every row and the event commit together, so a refused or failed baseline records nothing.
                await using var tx = await conn.BeginTransactionAsync(ct);
                var outcome = await RecordBaselineAsync(conn, tx, adopted, ct);
                if (outcome.Error is { } error)
                {
                    await RollBackTransactionAsync(tx);
                    return Result<MigrationOperationReport>.Fail(error);
                }

                if (!outcome.Recorded)
                {
                    // A rerun through the same ordinal finds every row recorded: change nothing.
                    await RollBackTransactionAsync(tx);
                    return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });
                }

                await tx.CommitAsync(ct);
                if (outcome.Claimed)
                    LogSchemaClaimed(options.SchemaName, options.SetName, options.SchemaOwner!, options.OwnerInstance!);
                LogBaselined(options.SetName, adopted.Count, JoinOrNone(adopted.Select(m => m.Label)));
                return Result<MigrationOperationReport>.Ok(new MigrationOperationReport
                {
                    Labels = adopted.Select(MigrationLabel.Of).ToList(),
                    Changed = true,
                    LockWaitMs = waitMs,
                });
            },
            ct);
    }

    /// <summary>Claims an owned schema and records the adopted migrations and the event inside the baseline's transaction.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="tx">The baseline transaction.</param>
    /// <param name="adopted">The source migrations to mark as applied.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <returns>The refusal, or none with whether rows were recorded and the schema was claimed.</returns>
    private async Task<(AppError? Error, bool Recorded, bool Claimed)> RecordBaselineAsync(
        DbConnection conn, DbTransaction tx, List<MigrationDescriptor> adopted, CancellationToken ct)
    {
        try
        {
            var guard = await GuardSchemaAsync(conn, tx, MigrationConstants.BaselineAppliedBy, ct);
            if (guard.Conflict is { } claimed)
                return (claimed, false, false);

            await history.EnsureTableAsync(conn, tx, ct);
            var applied = await history.GetAppliedAsync(conn, tx, ct);
            if (applied.Count > 0)
            {
                var recorded = applied.ToDictionary(row => row.Ordinal);
                if (adopted.All(m => recorded.TryGetValue(m.Ordinal, out var row) && MigrationDrift.Matches(m, row)))
                    return (null, false, false);

                return (AppErrorFactory.Conflict(
                    $"Set '{options.SetName}' already records {applied.Count} applied migrations; a baseline adopts only a set with no history. " +
                    "Apply the pending migrations instead."), false, false);
            }

            foreach (var migration in adopted)
                await history.RecordAsync(conn, tx, BuildEntry(migration, MigrationConstants.BaselineAppliedBy, elapsedMs: 0), ct);
            await _events.RecordAsync(conn, tx, MigrationEventVerbs.Baseline, adopted.Select(m => m.Ordinal), detail: null, ct);

            return (null, true, guard.Claimed);
        }
        catch
        {
            await RollBackTransactionAsync(tx);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<Result<MigrationOperationReport>> ClaimSchemaAsync(string owner, string instance, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(owner) || owner.Length > 120 || string.IsNullOrWhiteSpace(instance) || instance.Length > 200)
        {
            return Result<MigrationOperationReport>.Fail(AppErrorFactory.Validation(
                "A claim needs an owner of 1 to 120 characters and an instance of 1 to 200 characters."));
        }

        if (!MigrationConstants.SchemaNamePattern().IsMatch(options.SchemaName))
        {
            return Result<MigrationOperationReport>.Fail(AppErrorFactory.Validation(
                $"Set '{options.SetName}' cannot claim schema '{options.SchemaName}': not a lowercase identifier."));
        }

        return await RunLockedAsync(
            LockedVerbChecks.RenameOnly,
            async (conn, waitMs) =>
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    await dialect.EnsureSchemaAsync(conn, tx, options.SchemaName, ct);
                    await _owners.EnsureTableAsync(conn, tx, ct);
                    var marker = await _owners.ReadAsync(conn, tx, ct);
                    if (marker is not null && marker.SetName == options.SetName && marker.Owner == owner && marker.Instance == instance)
                    {
                        await RollBackTransactionAsync(tx);
                        return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged with { LockWaitMs = waitMs });
                    }

                    var detail = marker is null
                        ? $"claimed schema '{options.SchemaName}' for set '{options.SetName}' as '{owner}' of '{instance}'"
                        : $"moved schema '{options.SchemaName}' from set '{marker.SetName}' as '{marker.Owner}' of '{marker.Instance}' " +
                          $"to set '{options.SetName}' as '{owner}' of '{instance}'";
                    await _owners.ReplaceAsync(conn, tx, owner, instance, clock.GetUtcNow(), ClaimAppliedBy, ct);
                    await _events.RecordAsync(conn, tx, MigrationEventVerbs.Claim, [], detail, ct);
                    await tx.CommitAsync(ct);

                    LogClaimed(detail);
                    return Result<MigrationOperationReport>.Ok(new MigrationOperationReport { Changed = true, LockWaitMs = waitMs, Detail = detail });
                }
                catch
                {
                    await RollBackTransactionAsync(tx);
                    throw;
                }
            },
            ct);
    }
}
