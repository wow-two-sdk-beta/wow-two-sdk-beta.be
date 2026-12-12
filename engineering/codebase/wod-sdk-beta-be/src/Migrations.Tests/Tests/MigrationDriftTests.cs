using AwesomeAssertions;
using WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

namespace WoD.Sdk.Beta.Be.Migrations.Tests.Tests;

/// <summary>Verifies the one drift rule every verb shares.</summary>
public sealed class MigrationDriftTests
{
    [Fact]
    public void MigrationDrift_ShouldFindOnlyRowsWhoseTrimmedChecksumDiffers()
    {
        var source = new Dictionary<int, MigrationDescriptor>
        {
            [1] = Migration(1, "aaa"),
            [2] = Migration(2, "bbb"),
            [3] = Migration(3, "ccc"),
        };
        var padded = Row(1, "aaa   ");
        var changed = Row(2, "xxx");
        var orphan = Row(9, "zzz");

        var drifted = MigrationDrift.Find(source, [padded, changed, orphan]);

        drifted.Should().ContainSingle().Which.Should().BeSameAs(changed);
        MigrationDrift.Matches(source[1], padded).Should().BeTrue();
        MigrationDrift.Matches(source[2], changed).Should().BeFalse();
    }

    private static MigrationDescriptor Migration(int ordinal, string checksum) => new()
    {
        Ordinal = ordinal,
        Name = $"m{ordinal}",
        ApplySql = "select 1;",
        RollbackSql = "select 1;",
        Checksum = checksum,
        NoTransaction = false,
    };

    private static MigrationHistoryEntry Row(int ordinal, string checksum) => new() { Ordinal = ordinal, Name = $"m{ordinal}", Checksum = checksum };
}
