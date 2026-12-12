using System.Data.Common;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <inheritdoc />
    public async Task<Result<MigrationOperationReport>> SeedAsync(string appliedBy, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appliedBy);
        if (ScanSeeds().IsFailure(out var malformed, out var seeds))
            return Result<MigrationOperationReport>.Fail(malformed);
        if (seeds.Count == 0)
            return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged);

        return await RunLockedAsync(
            LockedVerbChecks.All,
            async (conn, waitMs) =>
            {
                var journal = await _seeder.ReadJournalAsync(conn, ct);
                var changed = seeds.Where(seed => journal.TryGetValue(seed.Name, out var checksum) && checksum != seed.Checksum).ToList();
                if (changed.Count > 0)
                {
                    return Result<MigrationOperationReport>.Fail(AppError.Of(
                        AppErrorType.Conflict,
                        $"Set '{options.SetName}': applied seed files changed since they ran: {string.Join(", ", changed.Select(seed => seed.Name))}. " +
                        "A seed file runs once; ship a correction as a new file.",
                        new Dictionary<string, object?> { ["changed"] = changed.Select(seed => seed.Name).ToList() }));
                }

                var applied = new List<MigrationSeedFile>();
                foreach (var seed in seeds.Where(seed => !journal.ContainsKey(seed.Name)))
                {
                    var ran = await RetryOnLockAsync(() => ApplySeedAsync(conn, seed, appliedBy, ct), seed.Name, ct);
                    if (!ran)
                    {
                        return Result<MigrationOperationReport>.Fail(Busy(
                            $"a table lock seed {seed.Name} needs stayed taken through {options.LockAttempts} attempts; seeded before it: {JoinOrNone(applied.Select(s => s.Name))}",
                            waitMs));
                    }

                    applied.Add(seed);
                    LogSeeded(seed.Name, seed.Tables.Sum(table => table.Rows.Count));
                }

                return Result<MigrationOperationReport>.Ok(new MigrationOperationReport
                {
                    Labels = applied.Select(seed => new MigrationLabel(seed.Name, null)).ToList(),
                    Changed = applied.Count > 0,
                    LockWaitMs = waitMs,
                });
            },
            ct);
    }

    /// <summary>Applies one seed file and its journal row in one transaction under the set's lock timeout.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="seed">The seed file.</param>
    /// <param name="appliedBy">The host stamp recorded on the journal row.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task ApplySeedAsync(DbConnection conn, MigrationSeedFile seed, string appliedBy, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            await dialect.SetLockTimeoutAsync(conn, tx, options.LockTimeout, ct);
            await _seeder.ApplyAsync(conn, tx, seed, appliedBy, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await RollBackTransactionAsync(tx);
            throw;
        }
    }
}
