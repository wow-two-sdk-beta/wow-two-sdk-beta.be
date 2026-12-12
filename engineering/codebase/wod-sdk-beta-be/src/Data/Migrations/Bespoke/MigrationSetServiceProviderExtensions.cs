using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

/// <summary>Represents the migrations one set applied in a multi-set run.</summary>
/// <param name="Set">The set name.</param>
/// <param name="Applied">The labels the set applied, empty when it was up to date.</param>
public sealed record MigrationSetApplied(string Set, IReadOnlyList<string> Applied);

/// <summary>Provides the multi-set entry points a host calls: the deploy step that applies, and the startup check that only reads.</summary>
/// <remarks>
///   - production applies migrations in an explicit deploy step (<c>wod-migrate apply</c>, or the image's own migrate command calling <see cref="ApplyMigrationSetsAsync"/>)
///   - a production host boots with <see cref="VerifyMigrationLevelsOnStartupAsync"/>; applying at boot is a development option
///   - neither creates the database: the CLI or the host's database bootstrap does
/// </remarks>
public static partial class MigrationSetServiceProviderExtensions
{
    private const string LoggerCategory = "WoD.Sdk.Beta.Be.Data.Migrations.Bespoke.MigrationSets";

    /// <summary>Applies every registered set's pending migrations in dependency order, or only the named sets, stopping at the first set that does not succeed.</summary>
    /// <remarks>
    ///   - runs <see cref="IMigrationEngine.ApplyAsync"/>, the same orchestration as <c>wod-migrate apply</c>: before any set runs a script, it refuses an unreadable source, an unmet dependency (missing from the database or below the level it names), a missing extension, an owner conflict, drift, an orphan below the level or an incompatible ahead, in any selected set
    ///   - a pending migration below the applied level, a lock held by another migrator and a failing script surface at the set that meets them, after the sets before it applied
    ///   - a malformed source maps to <c>Validation</c>, any other refusal to <c>Conflict</c>, a busy lock to <c>DbTimeout</c> carrying <see cref="MigrationConstants.BusyMetadataKey"/>, and a failed script to <c>Unexpected</c> carrying <c>sqlState</c>; the runner returns the failed script as a failure, logs its exception first, and the engine maps it to <see cref="MigrateOutcome.Failed"/>
    /// </remarks>
    /// <param name="services">The root service provider.</param>
    /// <param name="appliedBy">The host stamp recorded on each applied row, such as <c>deploy</c>, <c>cli</c> or <c>startup</c>.</param>
    /// <param name="setNames">The sets to run, or null for every set.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <returns>Each run set's applied labels, or the first unsuccessful set's failure prefixed with its name, or a <c>NotFound</c> failure for an unknown set.</returns>
    public static async Task<Result<IReadOnlyList<MigrationSetApplied>>> ApplyMigrationSetsAsync(
        this IServiceProvider services, string appliedBy, IReadOnlyCollection<string>? setNames = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(appliedBy);

        var registry = services.GetRequiredService<IMigrationSetRegistry>();
        if (Select(registry, setNames).IsFailure(out var unknown, out var selected))
            return Result<IReadOnlyList<MigrationSetApplied>>.Fail(unknown);

        var engine = services.GetService<IMigrationEngine>() ?? new MigrationEngine(registry);
        var run = await engine.ApplyAsync(selected, dryRun: false, appliedBy, ct).ConfigureAwait(false);

        if (run.Sets.FirstOrDefault(set => set.Status is MigrateOutcome.Busy or MigrateOutcome.Refused or MigrateOutcome.Failed) is { } unsuccessful)
            return Result<IReadOnlyList<MigrationSetApplied>>.Fail(ToError(unsuccessful));

        // A preflight refusal names the sets it blocked; a run-level refusal has no set results at all.
        if (run.Sets.Count == 0 && selected.Count > 0)
            return Result<IReadOnlyList<MigrationSetApplied>>.Fail(AppErrorFactory.Conflict(run.Message ?? "The migrate run was refused."));

        return Result<IReadOnlyList<MigrationSetApplied>>.Ok(
            run.Sets.Select(set => new MigrationSetApplied(set.Name, set.Applied.Select(label => label.Label).ToList())).ToList());
    }

    /// <summary>Checks every registered set's level, or only the named sets, without writing anything.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="setNames">The sets to check, or null for every set.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <returns>One report per checked set, or the first set's failure prefixed with its name, or a <c>NotFound</c> failure for an unknown set.</returns>
    public static async Task<Result<IReadOnlyList<MigrationLevelReport>>> CheckMigrationLevelsAsync(
        this IServiceProvider services, IReadOnlyCollection<string>? setNames = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        var registry = services.GetRequiredService<IMigrationSetRegistry>();
        if (Select(registry, setNames).IsFailure(out var unknown, out var names))
            return Result<IReadOnlyList<MigrationLevelReport>>.Fail(unknown);

        var reports = new List<MigrationLevelReport>(names.Count);
        foreach (var name in names)
        {
            if ((await registry.GetRunner(name).CheckLevelAsync(ct).ConfigureAwait(false)).IsFailure(out var error, out var report))
                return Result<IReadOnlyList<MigrationLevelReport>>.Fail(error with { Message = $"Set '{name}': {error.Message}" });

            // The default body of CheckLevelAsync cannot know the set it runs for.
            reports.Add(report with { Set = name });
        }

        return Result<IReadOnlyList<MigrationLevelReport>>.Ok(reports);
    }

    /// <summary>Stops the host when a set's database level differs from the code's — the production boot step, run in place of applying.</summary>
    /// <remarks>
    ///   - reads only: never migrates, creates or claims anything
    ///   - a compatible ahead (newer history this release survives) boots with a warning, under every policy
    ///   - a set under <see cref="MigrationLevelPolicy.Warn"/> logs any other difference and boots; an owner conflict always stops the host
    /// </remarks>
    /// <param name="services">The root service provider.</param>
    /// <param name="ct">Token to cancel the operation.</param>
    /// <exception cref="AppException">A set's check failed, such as on a malformed source.</exception>
    /// <exception cref="InvalidOperationException">A set's schema belongs to another owner, or its database is behind, incompatibly ahead, orphaned or drifted under <see cref="MigrationLevelPolicy.Fail"/>.</exception>
    public static async Task VerifyMigrationLevelsOnStartupAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The host has no result channel before its pipeline exists, so a failed check throws.
        var reports = (await services.CheckMigrationLevelsAsync(ct: ct).ConfigureAwait(false)).ValueOrThrow();
        var registry = services.GetRequiredService<IMigrationSetRegistry>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory) ?? NullLogger.Instance;

        var failures = new List<string>();
        foreach (var report in reports)
        {
            if (report.IsCurrent)
            {
                LogLevelCurrent(logger, report.Set, report.AppliedLevel);
                continue;
            }

            // A rollback onto history this release survives must boot: the newer release's expands are still in place.
            if (report.State == MigrationLevelState.AheadCompatible)
            {
                LogCompatibleAhead(logger, report.Describe());
                continue;
            }

            if (report.State == MigrationLevelState.OwnerConflict
                || registry.GetOptions(report.Set).LevelMismatch == MigrationLevelPolicy.Fail)
            {
                failures.Add(report.Describe());
                continue;
            }

            LogLevelMismatch(logger, report.Describe());
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                "The database does not match this build; run the migrate deploy step for this release before starting it. " +
                string.Join(" ", failures));
        }
    }

    /// <summary>Maps one set's unsuccessful result to the error a caller of <see cref="ApplyMigrationSetsAsync"/> receives.</summary>
    /// <param name="set">The set that was refused, busy or failed.</param>
    private static AppError ToError(MigrateSetResult set)
    {
        var message = $"Set '{set.Name}': {set.Message ?? set.Status.ToString().ToLowerInvariant()}";
        return set.Status switch
        {
            MigrateOutcome.Busy => AppError.Of(
                AppErrorType.DbTimeout, message,
                new Dictionary<string, object?> { [MigrationConstants.BusyMetadataKey] = true, ["lockWaitMs"] = set.LockWaitMs }),
            MigrateOutcome.Failed => AppError.Of(
                AppErrorType.Unexpected, message, set.SqlState is null ? null : new Dictionary<string, object?> { ["sqlState"] = set.SqlState }),
            _ when set.ErrorType == AppErrorType.Validation => AppErrorFactory.Validation(message),
            _ => AppErrorFactory.Conflict(message),
        };
    }

    /// <summary>Selects the sets to run in registration order, failing on a name no set has.</summary>
    /// <param name="registry">The registered sets.</param>
    /// <param name="setNames">The requested sets, or null or empty for every set.</param>
    private static Result<IReadOnlyList<string>> Select(IMigrationSetRegistry registry, IReadOnlyCollection<string>? setNames)
    {
        if (setNames is null || setNames.Count == 0)
            return Result<IReadOnlyList<string>>.Ok(registry.Names);

        var unknown = setNames.Where(name => !registry.Contains(name)).ToList();
        if (unknown.Count > 0)
        {
            return Result<IReadOnlyList<string>>.Fail(AppErrorFactory.NotFound(
                $"No migration set named {string.Join(", ", unknown.Select(name => $"'{name}'"))}; registered: {string.Join(", ", registry.Names)}."));
        }

        return Result<IReadOnlyList<string>>.Ok(registry.Names.Where(setNames.Contains).ToList());
    }

    [LoggerMessage(EventId = 3011, Level = LogLevel.Information, Message = "Migration set {Set} is current at {Level}.")]
    private static partial void LogLevelCurrent(ILogger logger, string set, int level);

    [LoggerMessage(EventId = 3012, Level = LogLevel.Warning, Message = "Migration level mismatch, starting anyway: {Report}")]
    private static partial void LogLevelMismatch(ILogger logger, string report);

    [LoggerMessage(EventId = 3024, Level = LogLevel.Warning, Message = "Migration set ahead of this release by migrations it survives, starting: {Report}")]
    private static partial void LogCompatibleAhead(ILogger logger, string report);
}
