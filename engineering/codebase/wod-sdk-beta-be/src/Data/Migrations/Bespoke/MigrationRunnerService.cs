using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WoD.Sdk.Beta.Be.Data.Abstractions;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;
using WoD.Sdk.Beta.Be.Data.Migrations.Bespoke.Parsers;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

/// <summary>Provides the apply, status, level-check, plan, seed and operator verbs of one migration set behind every host.</summary>
/// <remarks>
///   - one host migrates a set at a time, under the set's advisory locks, waiting at most <see cref="MigrationOptions.AdvisoryLockWait"/>
///   - a schema claimed by another set or owner, checksum drift, an orphan below the level or an incompatible ahead fails the apply before any script runs
///   - apply flow, lock scope, transaction handling, kinds and migration sets: bespoke.md
/// </remarks>
public sealed partial class MigrationRunnerService(
    IMigrationBroker migrations,
    IMigrationHistoryRepository history,
    IDbConnectionFactory connections,
    MigrationOptions options,
    ILogger<MigrationRunnerService> logger,
    IMigrationChecksumHasher checksumHasher,
    ISqlStatementParser statementParser,
    TimeProvider clock,
    IMigrationDialect dialect,
    IOptions<MigrationAuditOptions>? audit = null) : IMigrationRunnerService
{
    /// <summary>The host stamp on the history rows a dry run inserts and rolls back.</summary>
    private const string DryRunAppliedBy = "dry-run";

    /// <summary>The host stamp a <c>claim</c> records on the owner marker.</summary>
    private const string ClaimAppliedBy = "claim";

    private readonly MigrationSchemaOwnerStore _owners = new(dialect, options);
    private readonly MigrationSetLock _lock = new(dialect, options);
    private readonly MigrationEventStore _events = new(dialect, options, clock, audit);
    private readonly MigrationSeeder _seeder = new(dialect, options, clock);
    private readonly MigrationSetRenamer _renamer = new(dialect, options, clock, audit);

    /// <summary>What a locked verb checks after taking the set lock and before its body.</summary>
    /// <param name="RenameFormerSet">Whether to move the set's tables from a former set name first.</param>
    /// <param name="GuardSchema">Whether to refuse a schema another set, owner or instance has claimed.</param>
    /// <param name="ClaimedBy">The host stamp that creates the schema and records a first claim, or null to only verify the marker.</param>
    private readonly record struct LockedVerbChecks(bool RenameFormerSet, bool GuardSchema, string? ClaimedBy)
    {
        /// <summary>Gets the checks of rollback, forget, repair and seed: rename, then verify the marker.</summary>
        public static readonly LockedVerbChecks All = new(true, true, null);

        /// <summary>Gets the checks of baseline and claim: rename only, since they guard inside their own transaction.</summary>
        public static readonly LockedVerbChecks RenameOnly = new(true, false, null);

        /// <summary>Gets the checks of a dry run: none, since it renames and guards inside its rehearsal transaction.</summary>
        public static readonly LockedVerbChecks None = new(false, false, null);

        /// <summary>Gets the checks of apply: rename, then create the schema and claim it for <paramref name="appliedBy"/>.</summary>
        /// <param name="appliedBy">The host stamp the claim is recorded under.</param>
        public static LockedVerbChecks ClaimFor(string appliedBy) => new(true, true, appliedBy);
    }

    /// <summary>Moves the set's tables from a former set name before a locked verb reads them.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="tx">The verb's transaction, such as a dry run's, or null to commit the move on its own.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <returns>The conflict that refuses the verb, or null.</returns>
    private async Task<AppError?> RenameFormerSetAsync(DbConnection conn, DbTransaction? tx, CancellationToken ct)
    {
        var (conflict, renamedFrom) = await _renamer.RenameAsync(conn, tx, ct);
        if (renamedFrom is not null && tx is null)
            LogSetRenamed(options.SetName, renamedFrom);
        return conflict;
    }

    /// <summary>Creates an owned schema, refuses a schema another set, owner or instance has claimed, and records this set's claim when asked.</summary>
    /// <param name="conn">The open connection holding the advisory lock.</param>
    /// <param name="tx">The enclosing transaction, such as a dry run's, or null to run bare.</param>
    /// <param name="claimedBy">The host stamp to create the schema and record a first claim under, or null to only verify the marker.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <returns>The conflict error, or none when this set may migrate the schema, and whether this call recorded the claim.</returns>
    private async Task<(AppError? Conflict, bool Claimed)> GuardSchemaAsync(DbConnection conn, DbTransaction? tx, string? claimedBy, CancellationToken ct)
    {
        if (options.SchemaOwner is not null && claimedBy is not null)
            await dialect.EnsureSchemaAsync(conn, tx, options.SchemaName, ct);

        if (await _owners.ReadAsync(conn, tx, ct) is { } marker)
            return (_owners.DescribeConflict(marker) is { } conflict ? AppErrorFactory.Conflict(conflict) : null, false);

        if (options.SchemaOwner is null || claimedBy is null)
            return (null, false);

        await _owners.EnsureTableAsync(conn, tx, ct);
        await _owners.ClaimAsync(conn, tx, clock.GetUtcNow(), claimedBy, ct);
        return (null, true);
    }

    /// <summary>Opens a connection, takes the set lock, runs the checks and the body, and always releases the lock.</summary>
    /// <typeparam name="T">The verb's result value.</typeparam>
    /// <param name="checks">What to check after the lock and before the body.</param>
    /// <param name="body">The verb's work, given the open connection and the lock wait in milliseconds.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <param name="requireExtensions">Whether to refuse before the lock when the database lacks a required extension.</param>
    /// <returns>A refusal from the extensions, the lock or a check, else the body's result.</returns>
    private async Task<Result<T>> RunLockedAsync<T>(
        LockedVerbChecks checks, Func<DbConnection, long, Task<Result<T>>> body, CancellationToken ct, bool requireExtensions = false)
        where T : notnull
    {
        await using var conn = await connections.CreateOpenAsync(ct);
        if (requireExtensions && await FindMissingExtensionsAsync(conn, ct) is { Count: > 0 } missing)
            return Result<T>.Fail(MissingExtensionsError(missing));

        var (acquired, waitMs) = await _lock.AcquireAsync(conn, ct);
        if (!acquired)
            return Result<T>.Fail(LockBusy(waitMs));

        try
        {
            if (checks.RenameFormerSet && await RenameFormerSetAsync(conn, null, ct) is { } renameConflict)
                return Result<T>.Fail(renameConflict);

            if (checks.GuardSchema)
            {
                var guard = await GuardSchemaAsync(conn, null, checks.ClaimedBy, ct);
                if (guard.Conflict is { } claimed)
                    return Result<T>.Fail(claimed);
                if (guard.Claimed)
                    LogSchemaClaimed(options.SchemaName, options.SetName, options.SchemaOwner!, options.OwnerInstance!);
            }

            return await body(conn, waitMs);
        }
        finally
        {
            await ReleaseLockAsync(conn);
        }
    }

    /// <summary>Reads the history with each kind-less row's kind filled from the source, recording it first when asked.</summary>
    /// <param name="conn">The open connection.</param>
    /// <param name="tx">The enclosing transaction, or null.</param>
    /// <param name="source">The scanned source migrations.</param>
    /// <param name="backfill">Whether to record the filled kinds — apply does, under the set's lock.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task<IReadOnlyList<MigrationHistoryEntry>> ReadAppliedAsync(
        DbConnection conn, DbTransaction? tx, List<MigrationDescriptor> source, bool backfill, CancellationToken ct)
    {
        var applied = await history.GetAppliedAsync(conn, tx, ct);
        var bySource = source.ToDictionary(m => m.Ordinal);
        var filled = MigrationCompatibility.WithSourceKinds(applied, bySource);

        if (backfill)
        {
            var recorded = 0;
            for (var index = 0; index < applied.Count; index++)
            {
                if (applied[index].Kind is null && filled[index].Kind is { } kind)
                {
                    await history.UpdateKindAsync(conn, tx, applied[index].Ordinal, kind, filled[index].ContractSince, ct);
                    recorded++;
                }
            }

            if (recorded > 0)
                LogKindsRecorded(options.SetName, recorded);
        }

        return filled;
    }

    /// <summary>Applies the history rules before any script: no drift, no orphan below the level, and no ahead this release may not run on.</summary>
    /// <param name="source">The scanned source migrations.</param>
    /// <param name="applied">The applied rows, kinds filled.</param>
    /// <returns>The refusal, or null when the run may proceed.</returns>
    private AppError? VerifyHistory(List<MigrationDescriptor> source, IReadOnlyList<MigrationHistoryEntry> applied)
    {
        var byOrdinal = source.ToDictionary(m => m.Ordinal);
        var drifted = MigrationDrift.Find(byOrdinal, applied).Select(row => byOrdinal[row.Ordinal].Label).ToList();
        if (drifted.Count > 0)
        {
            return AppError.Of(
                AppErrorType.DataIntegrity,
                $"Applied migrations no longer match their source: {string.Join(", ", drifted)}.",
                new Dictionary<string, object?> { ["drifted"] = drifted });
        }

        var expectedLevel = source.Count == 0 ? 0 : source.Max(m => m.Ordinal);
        var orphaned = applied.Where(a => !byOrdinal.ContainsKey(a.Ordinal)).ToList();
        if (orphaned.Count == 0)
            return null;

        if (options.AllowOrphanedHistory)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                LogOrphanedHistory(string.Join(", ", orphaned.Select(o => o.Ordinal.ToString("D3", CultureInfo.InvariantCulture))));
            return null;
        }

        var below = orphaned.Where(row => row.Ordinal < expectedLevel).Select(row => row.Ordinal).ToList();
        if (below.Count > 0)
        {
            return AppError.Of(
                AppErrorType.DataIntegrity,
                $"History holds applied migrations absent from the source below its level: {string.Join(", ", below.Select(o => o.ToString("D3", CultureInfo.InvariantCulture)))}.",
                new Dictionary<string, object?> { ["orphaned"] = below });
        }

        var incompatible = MigrationCompatibility.IncompatibleAhead(applied, expectedLevel, options.Release);
        if (incompatible.Count > 0)
        {
            return AppError.Of(
                AppErrorType.DataIntegrity,
                $"Release {options.Release ?? "unknown"} may not run on newer history: {string.Join(", ", incompatible.Select(row => $"{row.Label} ({row.Kind ?? "no kind"}{(row.ContractSince is { } since ? $" since {since}" : "")})"))}.",
                new Dictionary<string, object?> { ["orphaned"] = incompatible.Select(row => row.Ordinal).ToList(), ["incompatible"] = true });
        }

        LogCompatibleAhead(options.SetName, JoinOrNone(orphaned.Select(row => row.Label)), options.Release ?? "unknown");
        return null;
    }

    /// <summary>Applies the pending rules before any script: no ordinal below the applied level outside a local run, and no unmet <c>@requires</c>.</summary>
    /// <param name="pending">The pending migrations.</param>
    /// <param name="applied">The applied rows.</param>
    /// <returns>The refusal, or null when the run may proceed.</returns>
    private AppError? VerifyPending(IReadOnlyList<MigrationDescriptor> pending, IReadOnlyList<MigrationHistoryEntry> applied)
    {
        var appliedLevel = applied.Count == 0 ? 0 : applied.Max(row => row.Ordinal);
        var below = pending.Where(m => m.Ordinal < appliedLevel).ToList();
        if (below.Count > 0 && options.LocalRun != true)
        {
            return AppError.Of(
                AppErrorType.Conflict,
                $"Set '{options.SetName}': pending migrations sit below the applied level {appliedLevel:D3}: {string.Join(", ", below.Select(m => m.Label))}. " +
                $"Renumber them above {appliedLevel:D3}; only a local run applies them in place.",
                new Dictionary<string, object?> { ["belowLevel"] = below.Select(m => m.Label).ToList() });
        }

        var requiring = pending.Where(m => m.Requires.Count > 0).ToList();
        if (requiring.Count > 0)
        {
            return AppError.Of(
                AppErrorType.Conflict,
                $"Set '{options.SetName}': {string.Join(", ", requiring.Select(m => $"{m.Label} requires {string.Join(", ", m.Requires)}"))}; " +
                "a required background migration must report finished first.",
                new Dictionary<string, object?> { ["requires"] = requiring.SelectMany(m => m.Requires).Distinct().ToList() });
        }

        return null;
    }

    /// <summary>Lists the source migrations the history lacks, in ordinal order.</summary>
    /// <param name="source">The scanned source migrations.</param>
    /// <param name="applied">The applied rows.</param>
    private static List<MigrationDescriptor> Pending(List<MigrationDescriptor> source, IReadOnlyList<MigrationHistoryEntry> applied)
    {
        var appliedOrdinals = applied.Select(a => a.Ordinal).ToHashSet();
        return source.Where(m => !appliedOrdinals.Contains(m.Ordinal)).ToList();
    }

    /// <summary>Lists the required extensions the database lacks; reads the catalog only when the set requires any.</summary>
    /// <param name="conn">The open connection.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    private async Task<IReadOnlyList<string>> FindMissingExtensionsAsync(DbConnection conn, CancellationToken ct)
    {
        if (options.RequiredExtensions.Count == 0)
            return [];

        var installed = await dialect.GetInstalledExtensionsAsync(conn, ct);
        return options.RequiredExtensions.Where(extension => installed is null || !installed.Contains(extension)).Distinct(StringComparer.Ordinal).ToList();
    }

    private AppError MissingExtensionsError(IReadOnlyList<string> missing) => AppError.Of(
        AppErrorType.Conflict,
        $"Set '{options.SetName}' needs extensions the database lacks: {string.Join(", ", missing)}. Create them as a superuser before the migrate step.",
        new Dictionary<string, object?> { ["missingExtensions"] = missing });

    private AppError LockBusy(long waitMs) => Busy(
        $"another session held its migrator lock for {waitMs} ms, past the {options.AdvisoryLockWait.TotalSeconds:0.#} s bound; run locks to see the holder",
        waitMs);

    private AppError Busy(string reason, long waitMs) => AppError.Of(
        AppErrorType.DbTimeout,
        $"Set '{options.SetName}' is busy: {reason}.",
        new Dictionary<string, object?> { [MigrationConstants.BusyMetadataKey] = true, ["lockWaitMs"] = waitMs });

    /// <summary>Records an event while a failure is already in flight, logging rather than masking a second failure.</summary>
    private async Task RecordEventQuietlyAsync(DbConnection conn, string verb, List<MigrationDescriptor> done, string detail)
    {
        if (done.Count == 0)
            return;

        try
        {
            await _events.RecordAsync(conn, null, verb, done.Select(m => m.Ordinal), detail, CancellationToken.None);
        }
        catch (DbException eventFailure)
        {
            LogRollbackFailed(eventFailure);
        }
    }

    /// <summary>Reads the source, parses <c>NNN-name</c> and each header, computes checksums, and returns migrations ordered by ordinal.</summary>
    private Result<List<MigrationDescriptor>> Scan()
    {
        if (migrations.Read().IsFailure(out var sourceError, out var rawMigrations))
            return Result<List<MigrationDescriptor>>.Fail(sourceError);

        var descriptors = new List<MigrationDescriptor>();

        foreach (var raw in rawMigrations)
        {
            // Parse the NNN-name prefix; reject anything that does not match.
            var match = MigrationConstants.FolderPattern().Match(raw.Name);
            if (!match.Success)
            {
                return Result<List<MigrationDescriptor>>.Fail(AppErrorFactory.Validation(
                    $"Migration folder '{raw.Name}' must match NNN-name (e.g. 001-baseline)."));
            }

            if (MigrationHeaderParser.Parse(raw.Name, raw.ApplySql).IsFailure(out var headerError, out var header))
                return Result<List<MigrationDescriptor>>.Fail(headerError);

            var usesSchema = raw.ApplySql.Contains(MigrationConstants.SchemaPlaceholder, StringComparison.Ordinal)
                || raw.RollbackSql.Contains(MigrationConstants.SchemaPlaceholder, StringComparison.Ordinal);
            if (usesSchema && !MigrationConstants.SchemaNamePattern().IsMatch(options.SchemaName))
            {
                return Result<List<MigrationDescriptor>>.Fail(AppErrorFactory.Validation(
                    $"Migration '{raw.Name}' uses {MigrationConstants.SchemaPlaceholder}, but SchemaName '{options.SchemaName}' " +
                    "is not a lowercase identifier (a-z, 0-9 and _, 63 characters at most)."));
            }

            descriptors.Add(new MigrationDescriptor
            {
                Ordinal = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                Name = match.Groups[2].Value,
                ApplySql = usesSchema ? dialect.SubstituteSchema(raw.ApplySql, options.SchemaName) : raw.ApplySql,
                RollbackSql = usesSchema ? dialect.SubstituteSchema(raw.RollbackSql, options.SchemaName) : raw.RollbackSql,
                // The checksum covers the script as authored, so one source reads the same under every schema.
                Checksum = checksumHasher.Hash(raw.ApplySql),
                NoTransaction = header.NoTransaction,
                Kind = header.Kind,
                ContractSince = header.ContractSince,
                Requires = header.Requires,
                LockTimeout = header.LockTimeout,
            });
        }

        // Reject two migrations claiming the same ordinal.
        var duplicate = descriptors.GroupBy(d => d.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            return Result<List<MigrationDescriptor>>.Fail(AppErrorFactory.Validation(
                $"Duplicate migration ordinal {duplicate.Key:D3}: {string.Join(", ", duplicate.Select(d => d.Name))}."));
        }

        return Result<List<MigrationDescriptor>>.Ok(descriptors.OrderBy(d => d.Ordinal).ToList());
    }

    /// <summary>Reads and validates the set's seed files, ordered by ordinal.</summary>
    private Result<List<MigrationSeedFile>> ScanSeeds()
    {
        if (migrations.ReadSeeds().IsFailure(out var sourceError, out var rawSeeds))
            return Result<List<MigrationSeedFile>>.Fail(sourceError);

        var seeds = new List<MigrationSeedFile>(rawSeeds.Count);
        foreach (var raw in rawSeeds)
        {
            if (MigrationSeedParser.Parse(raw, checksumHasher).IsFailure(out var error, out var seed))
                return Result<List<MigrationSeedFile>>.Fail(error);
            seeds.Add(seed);
        }

        var duplicate = seeds.GroupBy(seed => seed.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            return Result<List<MigrationSeedFile>>.Fail(AppErrorFactory.Validation(
                $"Duplicate seed ordinal {duplicate.Key:D3}: {string.Join(", ", duplicate.Select(seed => seed.Name))}."));
        }

        return Result<List<MigrationSeedFile>>.Ok(seeds.OrderBy(seed => seed.Ordinal).ToList());
    }

    /// <summary>Builds the history entry recorded for an applied migration.</summary>
    /// <param name="migration">The applied migration.</param>
    /// <param name="appliedBy">The host stamp recorded on the row.</param>
    /// <param name="elapsedMs">The apply duration in milliseconds.</param>
    private MigrationHistoryEntry BuildEntry(MigrationDescriptor migration, string appliedBy, long elapsedMs) => new()
    {
        Ordinal = migration.Ordinal,
        Version = options.Version,
        Name = migration.Name,
        Checksum = migration.Checksum,
        AppliedAt = clock.GetUtcNow(),
        AppliedBy = appliedBy,
        ExecutionMs = elapsedMs,
        Kind = MigrationCompatibility.ToText(migration.Kind),
        ContractSince = migration.ContractSince,
    };

    [LoggerMessage(EventId = 3001, Level = LogLevel.Information, Message = "Migrations up to date ({Count} applied).")]
    private partial void LogUpToDate(int count);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Information, Message = "Applied {Migration} in {Elapsed}ms.")]
    private partial void LogApplied(string migration, long elapsed);

    [LoggerMessage(EventId = 3003, Level = LogLevel.Information, Message = "Rolled back {Migration}.")]
    private partial void LogRolledBack(string migration);

    [LoggerMessage(EventId = 3004, Level = LogLevel.Warning, Message = "Applying over orphaned history (ordinals {Orphaned}) — running binary may be older than the database.")]
    private partial void LogOrphanedHistory(string orphaned);

    [LoggerMessage(EventId = 3005, Level = LogLevel.Error, Message = "Migration {Failed} failed; rolled back {RolledBack}, so none of them is recorded. Committed earlier in this run: {Committed}. Not attempted: {NotAttempted}.")]
    private partial void LogBatchRolledBack(Exception exception, string failed, string rolledBack, string committed, string notAttempted);

    [LoggerMessage(EventId = 3006, Level = LogLevel.Error, Message = "No-transaction migration {Failed} failed outside a transaction; it is not recorded and may be partially applied. Committed earlier in this run: {Committed}. Not attempted: {NotAttempted}.")]
    private partial void LogBareFailure(Exception exception, string failed, string committed, string notAttempted);

    [LoggerMessage(EventId = 3007, Level = LogLevel.Error, Message = "Rolling back a migration transaction or releasing a lock failed; disposing the connection ends it.")]
    private partial void LogRollbackFailed(Exception exception);

    [LoggerMessage(EventId = 3008, Level = LogLevel.Information, Message = "Dry run rehearsed {Rehearsed} of {Pending} pending migrations and rolled back. Not rehearsed (no-transaction): {NotRehearsed}.")]
    private partial void LogDryRunPassed(int rehearsed, int pending, string notRehearsed);

    [LoggerMessage(EventId = 3009, Level = LogLevel.Warning, Message = "Dry run failed at {Migration}: {Error}. Succeeded before it: {Succeeded}. The rehearsal was rolled back.")]
    private partial void LogDryRunFailed(string migration, string error, string succeeded);

    [LoggerMessage(EventId = 3010, Level = LogLevel.Information, Message = "Schema {Schema} claimed by set {Set} as {Owner} of instance {Instance}.")]
    private partial void LogSchemaClaimed(string schema, string set, string owner, string instance);

    [LoggerMessage(EventId = 3013, Level = LogLevel.Warning, Message = "Baselined set {Set}: marked {Count} migrations as applied without running them: {Migrations}.")]
    private partial void LogBaselined(string set, int count, string migrations);

    [LoggerMessage(EventId = 3016, Level = LogLevel.Warning, Message = "Set {Set} is ahead of this release by migrations it survives ({Migrations}); release {Release} proceeds.")]
    private partial void LogCompatibleAhead(string set, string migrations, string release);

    [LoggerMessage(EventId = 3017, Level = LogLevel.Warning, Message = "A table lock {Migration} needs is taken (attempt {Attempt} of {Attempts}); the batch rolled back and runs again.")]
    private partial void LogLockRetry(string migration, int attempt, int attempts);

    [LoggerMessage(EventId = 3018, Level = LogLevel.Error, Message = "A table lock {Migration} needs stayed taken through {Attempts} attempts; the run reports busy.")]
    private partial void LogLockGivenUp(string migration, int attempts);

    [LoggerMessage(EventId = 3019, Level = LogLevel.Information, Message = "Set {Set}: recorded the kind of {Count} history rows applied before kinds existed.")]
    private partial void LogKindsRecorded(string set, int count);

    [LoggerMessage(EventId = 3020, Level = LogLevel.Warning, Message = "Set {Set}: forgot history rows {Migrations} without running SQL.")]
    private partial void LogForgot(string set, string migrations);

    [LoggerMessage(EventId = 3021, Level = LogLevel.Warning, Message = "Claim: {Detail}.")]
    private partial void LogClaimed(string detail);

    [LoggerMessage(EventId = 3022, Level = LogLevel.Warning, Message = "Set {Set}: unlock {Detail}.")]
    private partial void LogUnlocked(string set, string detail);

    [LoggerMessage(EventId = 3023, Level = LogLevel.Information, Message = "Seeded {Seed}: {Rows} rows.")]
    private partial void LogSeeded(string seed, int rows);

    [LoggerMessage(EventId = 3025, Level = LogLevel.Information, Message = "Set {Set}: moved its history from former set name {Former}.")]
    private partial void LogSetRenamed(string set, string former);

    [LoggerMessage(EventId = 3026, Level = LogLevel.Warning, Message = "Dropped the invalid index {Schema}.{Index} a failed concurrent build left behind.")]
    private partial void LogInvalidIndexDropped(string schema, string index);
}
