namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

/// <summary>Tells whether an applied history row still matches the source migration it recorded.</summary>
/// <remarks>The history column pads the checksum, so a row matches by its trimmed checksum.</remarks>
internal static class MigrationDrift
{
    /// <summary>Lists the applied rows whose source migration exists with another checksum.</summary>
    /// <param name="byOrdinal">The source migrations by ordinal.</param>
    /// <param name="applied">The applied history rows; a row with no source migration is an orphan, not drift.</param>
    public static IReadOnlyList<MigrationHistoryEntry> Find(IReadOnlyDictionary<int, MigrationDescriptor> byOrdinal, IEnumerable<MigrationHistoryEntry> applied) =>
        applied.Where(row => byOrdinal.TryGetValue(row.Ordinal, out var migration) && !Matches(migration, row)).ToList();

    /// <summary>Tells whether the row's trimmed checksum equals the source migration's.</summary>
    /// <param name="migration">The source migration.</param>
    /// <param name="row">The applied history row.</param>
    public static bool Matches(MigrationDescriptor migration, MigrationHistoryEntry row) => row.Checksum.Trim() == migration.Checksum;
}
