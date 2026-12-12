using System.Data.Common;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <summary>Releases the set's advisory locks without masking an earlier failure; a broken session ends them anyway.</summary>
    /// <param name="conn">The connection that holds the locks.</param>
    private async Task ReleaseLockAsync(DbConnection conn)
    {
        try
        {
            await _lock.ReleaseAsync(conn, CancellationToken.None);
        }
        catch (DbException releaseFailure)
        {
            LogRollbackFailed(releaseFailure);
        }
        catch (InvalidOperationException releaseFailure)
        {
            LogRollbackFailed(releaseFailure);
        }
    }

    /// <summary>Restores the session's lock timeout after a no-transaction script without masking an earlier failure.</summary>
    /// <param name="conn">The connection.</param>
    private async Task ResetLockTimeoutAsync(DbConnection conn)
    {
        try
        {
            await dialect.ResetLockTimeoutAsync(conn, CancellationToken.None);
        }
        catch (DbException resetFailure)
        {
            LogRollbackFailed(resetFailure);
        }
    }

    /// <inheritdoc />
    public async Task<Result<IReadOnlyList<MigrationLockHolder>>> GetLockHoldersAsync(CancellationToken ct = default)
    {
        await using var conn = await connections.CreateOpenAsync(ct);
        return Result<IReadOnlyList<MigrationLockHolder>>.Ok(await dialect.GetLockHoldersAsync(conn, _lock.Keys, ct));
    }

    /// <inheritdoc />
    /// <remarks>Takes no lock — the holder it ends is the one that has it — and records the event bare.</remarks>
    public async Task<Result<MigrationOperationReport>> UnlockAsync(CancellationToken ct = default)
    {
        await using var conn = await connections.CreateOpenAsync(ct);
        var holders = await dialect.GetLockHoldersAsync(conn, _lock.Keys, ct);
        if (holders.Count == 0)
            return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged);

        var ended = new List<string>();
        foreach (var holder in holders.DistinctBy(holder => holder.Pid))
        {
            if (await dialect.TerminateSessionAsync(conn, holder.Pid, ct))
                ended.Add($"pid {holder.Pid} ({holder.ApplicationName ?? "no application name"}, {holder.Key} key)");
        }

        if (ended.Count == 0)
            return Result<MigrationOperationReport>.Ok(MigrationOperationReport.Unchanged);

        var detail = "ended " + string.Join("; ", ended);
        await _events.RecordAsync(conn, null, MigrationEventVerbs.Unlock, [], detail, ct);
        LogUnlocked(options.SetName, detail);
        return Result<MigrationOperationReport>.Ok(new MigrationOperationReport { Changed = true, Detail = detail });
    }
}
