using Dapper;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

public sealed partial class MigrationRunnerService
{
    /// <inheritdoc />
    public string? ReadDatabaseName()
    {
        using var connection = connections.Create();
        var name = options.Provider == DatabaseProvider.Sqlite ? Path.GetFileName(connection.DataSource) : connection.Database;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <inheritdoc />
    public async Task<Result<MigrationPlan>> PlanAsync(CancellationToken ct = default)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationPlan>.Fail(malformed);

        await using var conn = await connections.CreateOpenAsync(ct);
        var applied = await history.ExistsAsync(conn, null, ct) ? await history.GetAppliedAsync(conn, null, ct) : [];

        return Result<MigrationPlan>.Ok(new MigrationPlan
        {
            Set = options.SetName,
            AppliedLevel = applied.Count == 0 ? 0 : applied.Max(row => row.Ordinal),
            ExpectedLevel = source.Count == 0 ? 0 : source.Max(migration => migration.Ordinal),
            Pending = Pending(source, applied),
        });
    }

    /// <inheritdoc />
    /// <remarks>Reads the history and the owner marker only; a fresh database stays untouched and no lock is taken.</remarks>
    public async Task<Result<MigrationStatus>> GetStatusAsync(CancellationToken ct = default)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationStatus>.Fail(malformed);

        var byOrdinal = source.ToDictionary(m => m.Ordinal);

        await using var conn = await connections.CreateOpenAsync(ct);
        var applied = await history.ExistsAsync(conn, null, ct)
            ? await ReadAppliedAsync(conn, null, source, backfill: false, ct)
            : [];
        var schemaOwner = await _owners.ReadAsync(conn, null, ct);

        // Diff source against applied to classify drift, orphans, and pending.
        var drifted = MigrationDrift.Find(byOrdinal, applied).Select(row => byOrdinal[row.Ordinal]).ToList();
        var orphaned = applied.Where(a => !byOrdinal.ContainsKey(a.Ordinal)).Select(a => a.Ordinal).ToList();

        return Result<MigrationStatus>.Ok(new MigrationStatus
        {
            Applied = applied, Pending = Pending(source, applied), Drifted = drifted, Orphaned = orphaned, SchemaOwner = schemaOwner,
        });
    }

    /// <inheritdoc />
    /// <remarks>Reads the history, the owner marker and the extensions only; a fresh database stays untouched.</remarks>
    public async Task<Result<MigrationLevelReport>> CheckLevelAsync(CancellationToken ct = default)
    {
        if (Scan().IsFailure(out var malformed, out var source))
            return Result<MigrationLevelReport>.Fail(malformed);

        await using var conn = await connections.CreateOpenAsync(ct);
        var applied = await history.ExistsAsync(conn, null, ct)
            ? await ReadAppliedAsync(conn, null, source, backfill: false, ct)
            : [];
        var schemaOwner = await _owners.ReadAsync(conn, null, ct);
        var missing = await FindMissingExtensionsAsync(conn, ct);

        var byOrdinal = source.ToDictionary(m => m.Ordinal);
        var drifted = MigrationDrift.Find(byOrdinal, applied).Select(row => byOrdinal[row.Ordinal].Label).ToList();

        return Result<MigrationLevelReport>.Ok(MigrationLevelReport.Create(
            options.SetName, byOrdinal.Keys, applied, Pending(source, applied).Select(m => m.Label).ToList(), drifted,
            options.AllowOrphanedHistory, schemaOwner, schemaOwner is null ? null : _owners.DescribeConflict(schemaOwner),
            options.Release, missing));
    }

    /// <inheritdoc />
    /// <remarks>Finds the set's schema through its owner marker, else the one schema holding <c>{set}_migration_history</c>.</remarks>
    public async Task<int?> ReadSetLevelAsync(string setName, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(setName);

        await using var conn = await connections.CreateOpenAsync(ct);
        var table = setName == MigrationConstants.DefaultSetName ? "migration_history" : $"{setName}_migration_history";
        var schema = await _owners.FindSchemaOfSetAsync(conn, null, setName, ct);
        if (schema is null && await dialect.FindTableSchemasAsync(conn, null, table, ct) is [var only])
            schema = only;

        if (schema is null || !await dialect.TableExistsAsync(conn, null, schema, table, ct))
            return null;

        var level = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(
            $"SELECT MAX(ordinal) FROM {dialect.QualifyHistoryTable(schema, table)}", cancellationToken: ct));
        return level ?? 0;
    }
}
