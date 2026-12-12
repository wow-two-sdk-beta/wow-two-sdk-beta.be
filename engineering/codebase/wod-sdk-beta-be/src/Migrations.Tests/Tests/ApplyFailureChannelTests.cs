using AwesomeAssertions;
using Dapper;
using Npgsql;
using WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;
using WoD.Sdk.Beta.Be.Foundation.Errors;
using WoD.Sdk.Beta.Be.Foundation.Results;
using WoD.Sdk.Beta.Be.Migrations.Tests.Harness;
using WoD.Sdk.Beta.Be.Testing.Data.Migrations;

namespace WoD.Sdk.Beta.Be.Migrations.Tests.Tests;

/// <summary>Verifies on PostgreSQL that a failing script is a failed result, and only a cancellation is thrown.</summary>
[Collection(PostgresMigrationCollection.Name)]
public sealed class ApplyFailureChannelTests(MigratorPostgresFixture fixture) : MigratorTestBase(fixture)
{
    [Fact]
    public async Task Apply_ShouldReturnAFailedResult_WhenAScriptFails()
    {
        Workspace.Write("001-items", "create table channel_item(id integer primary key);", "drop table channel_item;");
        Workspace.Write("002-broken", "select 1 from channel_missing;", "-- nothing to undo");

        await using var migrator = CreateMigrator(options => options.TransactionScope = MigrationTransactionScope.PerMigration);
        var result = await migrator.Runner.ApplyAsync("deploy", CancellationToken.None);

        result.IsFailure(out var error, out _).Should().BeTrue();
        error!.Type.Should().Be(AppErrorType.Unexpected);
        error.Message.Should().StartWith("002-broken failed: ");
        error.Metadata.Should().Contain("sqlState", PostgresErrorCodes.UndefinedTable);
        error.Metadata.Should().Contain("scriptFailed", "002-broken");
        error.Metadata.Should().Contain("committed", "001-items");

        // The earlier unit stays committed; the failed one rolled back.
        (await migrator.ReadHistoryAsync()).Select(row => row.Ordinal).Should().Equal(1);
        (await migrator.HasTableAsync("channel_item")).Should().BeTrue();
    }

    [Fact]
    public async Task Apply_ShouldNameTheFailingFile_WhenABatchUnitFailsMidway()
    {
        // A bare script closes its own unit, so 002 to 004 are one Batch unit that fails at its middle file.
        Workspace.Write("001-bare", "-- @no-transaction\ncreate table if not exists channel_bare(id integer primary key);", "drop table channel_bare;");
        Workspace.Write("002-first", "create table channel_first(id integer primary key);", "drop table channel_first;");
        Workspace.Write("003-broken", "select 1 from channel_missing;", "-- nothing to undo");
        Workspace.Write("004-last", "create table channel_last(id integer primary key);", "drop table channel_last;");

        await using var migrator = CreateMigrator(options => options.TransactionScope = MigrationTransactionScope.Batch);
        var result = await migrator.Runner.ApplyAsync("deploy", CancellationToken.None);

        result.IsFailure(out var error, out _).Should().BeTrue();
        error!.Message.Should().StartWith("003-broken failed: ");
        error.Metadata.Should().Contain("scriptFailed", "003-broken");
        error.Metadata.Should().Contain("committed", "001-bare");

        // The earlier unit stays committed; the whole failed Batch rolled back, the file before the failure with it.
        (await migrator.ReadHistoryAsync()).Select(row => row.Ordinal).Should().Equal(1);
        (await migrator.HasTableAsync("channel_bare")).Should().BeTrue();
        (await migrator.HasTableAsync("channel_first")).Should().BeFalse();
        (await migrator.HasTableAsync("channel_last")).Should().BeFalse();
    }

    [Fact]
    public async Task Apply_ShouldReleaseTheLock_WhenAScriptFails()
    {
        Workspace.Write("001-broken", "select 1 from channel_missing;", "-- nothing to undo");

        await using var failing = CreateMigrator();
        (await failing.Runner.ApplyAsync("deploy", CancellationToken.None)).IsFailure(out _, out _).Should().BeTrue();

        // The failed runner is still open, so only its own release can have freed the set's advisory lock.
        Workspace.OverwriteApply("001-broken", "create table channel_fixed(id integer primary key);");
        await using var another = CreateMigrator(options => options.AdvisoryLockWait = TimeSpan.FromSeconds(5));
        var result = await another.Runner.ApplyAsync("deploy", CancellationToken.None);

        result.IsFailure(out var error, out var report).Should().BeFalse(error?.Message);
        report!.Changed.Should().BeTrue();
        report.LockWaitMs.Should().BeLessThan(2_000, "a freed lock is taken at once, not after the wait bound");
        (await another.HasTableAsync("channel_fixed")).Should().BeTrue();
    }

    [Fact]
    public async Task ApplyPending_ShouldReturnAFailedResult_WhenAScriptFails()
    {
        Workspace.Write("001-broken", "select 1 from channel_missing;", "-- nothing to undo");

        await using var migrator = CreateMigrator();
        var result = await migrator.Runner.ApplyPendingAsync("deploy", CancellationToken.None);

        result.IsFailure(out var error, out _).Should().BeTrue();
        error!.Metadata.Should().Contain("committed", "none");
        (await migrator.ReadHistoryAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Apply_ShouldStillThrow_WhenCancelled()
    {
        Workspace.Write("001-slow", "select pg_sleep(60);", "-- nothing to undo");

        await using var migrator = CreateMigrator();
        using var cancellation = new CancellationTokenSource();
        var apply = migrator.Runner.ApplyAsync("deploy", cancellation.Token);
        await WaitUntilRunningAsync(migrator);
        await cancellation.CancelAsync();

        var thrown = await Record.ExceptionAsync(() => apply);

        thrown.Should().BeAssignableTo<OperationCanceledException>();
        (await migrator.ReadHistoryAsync()).Should().BeEmpty();
    }

    /// <summary>Waits until the sleeping script is the statement another session is running.</summary>
    private static async Task WaitUntilRunningAsync(MigratorHarness migrator)
    {
        await using var connection = await migrator.OpenConnectionAsync();
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var running = await connection.ExecuteScalarAsync<int>(
                "select count(*) from pg_stat_activity where state = 'active' and pid <> pg_backend_pid() and query like '%pg_sleep(60)%'");
            if (running > 0)
                return;

            await Task.Delay(50);
        }

        throw new TimeoutException("The slow script never started.");
    }
}
