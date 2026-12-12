using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using System.Transactions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WoD.Sdk.Beta.Be.Data.EntityFrameworkCore.Transactions;
using WoD.Sdk.Beta.Be.Data.Sessions;
using WoD.Sdk.Beta.Be.Data.Tests.Harness;
using WoD.Sdk.Beta.Be.Testing.Data.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Data.Tests.Tests;

/// <summary>One atomic unit of work for library code: its own transaction, or a savepoint of the current one.</summary>
[Collection(DataTestCollection.Name)]
public sealed class DbContextTransactionTests(DataTestDb testDb)
    : RelationalTestBase<DataTestDb, DataTestDbContext>(testDb)
{
    [Fact]
    public async Task InTransaction_ShouldCommitItsOwnTransaction_WhenNoneIsActive()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);

        int result = await context.InTransactionAsync(async token =>
        {
            context.Notes.Add(new Note { Text = "kept" });
            await context.SaveChangesAsync(token);
            return 7;
        });

        Assert.Equal(7, result);
        Assert.Null(context.Database.CurrentTransaction);
        await using var observer = NewNoteContext(connection);
        Assert.Equal(["kept"], await observer.Notes.Select(note => note.Text).ToListAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldRollBackItsOwnTransaction_AndDetachTheWork_WhenWorkThrows()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        var note = new Note { Text = "lost" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(async token =>
        {
            context.Notes.Add(note);
            await context.SaveChangesAsync(token);
            throw new InvalidOperationException("work failed");
        }));

        Assert.Null(context.Database.CurrentTransaction);
        Assert.Equal(EntityState.Detached, context.Entry(note).State);
        await using var observer = NewNoteContext(connection);
        Assert.Equal(0, await observer.Notes.CountAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldRollBackAndReturnTheValue_WhenKeepReturnsFalse()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        var note = new Note { Text = "discarded" };

        int result = await context.InTransactionAsync(
            async token =>
            {
                context.Notes.Add(note);
                await context.SaveChangesAsync(token);
                return 42;
            },
            keep: value => value != 42);

        Assert.Equal(42, result);
        Assert.Null(context.Database.CurrentTransaction);
        Assert.Equal(EntityState.Detached, context.Entry(note).State);
        await using var observer = NewNoteContext(connection);
        Assert.Equal(0, await observer.Notes.CountAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldRollBackOnlyItsSavepoint_WhenJoiningAnOpenTransaction()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        await using var outer = await context.Database.BeginTransactionAsync();
        context.Notes.Add(new Note { Text = "outer" });
        await context.SaveChangesAsync();

        bool value = await context.InTransactionAsync(
            async token =>
            {
                context.Notes.Add(new Note { Text = "inner" });
                await context.SaveChangesAsync(token);
                return true;
            },
            keep: _ => false);
        await outer.CommitAsync();

        Assert.True(value);
        await using var observer = NewNoteContext(connection);
        Assert.Equal(["outer"], await observer.Notes.Select(note => note.Text).ToListAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldFlushTheCallersPendingChanges_BeforeItsSavepoint()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        await using var outer = await context.Database.BeginTransactionAsync();
        context.Notes.Add(new Note { Text = "pending" }); // never saved by the caller

        await context.InTransactionAsync(
            async token =>
            {
                context.Notes.Add(new Note { Text = "inner" });
                await context.SaveChangesAsync(token);
                return 0;
            },
            keep: _ => false);
        await outer.CommitAsync();

        await using var observer = NewNoteContext(connection);
        Assert.Equal(["pending"], await observer.Notes.Select(note => note.Text).ToListAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldRunInsideADataSessionUnit()
    {
        var services = new ServiceCollection();
        services.AddDbContext<DataTestDbContext>(TestDb.ApplyProvider);
        services.AddDataSession<DataTestDbContext>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IDataSession>();
        var context = scope.ServiceProvider.GetRequiredService<DataTestDbContext>();
        await using var unit = await session.BeginAsync();
        context.Widgets.Add(Widget("session"));

        await context.InTransactionAsync(
            async token =>
            {
                context.Widgets.Add(Widget("helper"));
                await context.SaveChangesAsync(token);
                return 0;
            },
            keep: _ => false);
        await unit.CompleteAsync();

        Assert.Equal(DataSessionState.Committed, session.State);
        await using var observer = TestDb.NewContext();
        Assert.Equal(["session"], await observer.Widgets.Select(widget => widget.Name).ToListAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldRunUnderARetryingExecutionStrategy()
    {
        var services = new ServiceCollection();
        services.AddDbContext<DataTestDbContext>(builder =>
        {
            TestDb.ApplyProvider(builder);
            builder.UseNpgsql(TestDb.ConnectionString, provider => provider.EnableRetryOnFailure());
        });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<DataTestDbContext>();

        await context.InTransactionAsync(async token =>
        {
            context.Widgets.Add(Widget("retrying"));
            await context.SaveChangesAsync(token);
        });

        await using var observer = TestDb.NewContext();
        Assert.Equal("retrying", (await observer.Widgets.SingleAsync()).Name);
    }

    [Fact]
    public async Task InTransaction_ShouldRunWithoutATransaction_OnANonRelationalProvider()
    {
        var options = new DbContextOptionsBuilder<NoteContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var context = new NoteContext(options);
        var discarded = new Note { Text = "discarded" };

        await context.InTransactionAsync(
            async token =>
            {
                context.Notes.Add(discarded);
                return await Task.FromResult(1);
            },
            keep: _ => false);
        await context.InTransactionAsync(async token =>
        {
            context.Notes.Add(new Note { Text = "kept" });
            await Task.CompletedTask;
        });

        Assert.Equal(EntityState.Detached, context.Entry(discarded).State);
        await using var observer = new NoteContext(options);
        Assert.Equal(["kept"], await observer.Notes.Select(note => note.Text).ToListAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldRefuseAnAmbientTransactionScope()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        bool ran = false;

        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(token =>
        {
            ran = true;
            return Task.FromResult(1);
        }));

        Assert.False(ran);
        Assert.Contains("TransactionScope", failure.Message);
    }

    [Fact]
    public async Task InTransaction_ShouldRefuseToStartItsOwnUnit_WhileTheContextHasPendingChanges()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        var pending = new Note { Text = "pending" };
        context.Notes.Add(pending);
        bool ran = false;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(token =>
        {
            ran = true;
            return Task.FromResult(1);
        }));

        Assert.False(ran);
        Assert.Contains("SaveChanges", failure.Message);
        Assert.Equal(EntityState.Added, context.Entry(pending).State);
        Assert.Null(context.Database.CurrentTransaction);
    }

    [Fact]
    public async Task InTransaction_ShouldRefuseToRunUnprotected_WhileTheContextHasPendingChanges()
    {
        await using var context = NewInMemoryContext();
        var pending = new Note { Text = "pending" };
        context.Notes.Add(pending);
        bool ran = false;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(token =>
        {
            ran = true;
            return Task.FromResult(1);
        }));

        Assert.False(ran);
        Assert.Contains("SaveChanges", failure.Message);
        Assert.Equal(EntityState.Added, context.Entry(pending).State);
    }

    [Fact]
    public async Task InTransaction_ShouldRollBackItsSavepointAndRethrow_WhenJoinedWorkThrows()
    {
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection);
        await using var outer = await context.Database.BeginTransactionAsync();
        var kept = new Note { Text = "outer" };
        context.Notes.Add(kept);
        await context.SaveChangesAsync();
        var lost = new Note { Text = "inner" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(async token =>
        {
            context.Notes.Add(lost);
            await context.SaveChangesAsync(token);
            throw new InvalidOperationException("work failed");
        }));

        Assert.Equal(outer.TransactionId, context.Database.CurrentTransaction?.TransactionId);
        Assert.Equal(EntityState.Detached, context.Entry(lost).State);
        Assert.Equal(EntityState.Unchanged, context.Entry(kept).State);
        await outer.CommitAsync();
        await using var observer = NewNoteContext(connection);
        Assert.Equal(["outer"], await observer.Notes.Select(note => note.Text).ToListAsync());
    }

    [Fact]
    public async Task InTransaction_ShouldReleaseItsSavepointAndKeepTheWork_WhenJoinedAndKeepReturnsTrue()
    {
        var recorder = new SavepointRecorder();
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection, interceptor: recorder);
        await using var outer = await context.Database.BeginTransactionAsync();
        context.Notes.Add(new Note { Text = "outer" });
        await context.SaveChangesAsync();
        recorder.Events.Clear();
        var inner = new Note { Text = "inner" };

        bool value = await context.InTransactionAsync(
            async token =>
            {
                context.Notes.Add(inner);
                await context.SaveChangesAsync(token);
                return true;
            },
            keep: result => result);
        await outer.CommitAsync();

        Assert.True(value);
        Assert.DoesNotContain("rolled-back", recorder.Events);
        Assert.NotEmpty(recorder.Events);
        Assert.Equal(recorder.Events.Count(name => name == "created"), recorder.Events.Count(name => name == "released")); // none left open
        Assert.Equal(EntityState.Unchanged, context.Entry(inner).State);
        await using var observer = NewNoteContext(connection);
        Assert.Equal(["inner", "outer"], await observer.Notes.Select(note => note.Text).OrderBy(text => text).ToListAsync());
    }

    [Theory]
    [InlineData("owned")]
    [InlineData("joined")]
    [InlineData("unprotected")]
    public async Task InTransaction_ShouldRethrowTheOriginalFailure_AndClearTheTracker_WhenTheRestoreFails(string mode)
    {
        var log = new EventLog();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(log));
        await using var connection = await OpenAsync();
        await using var context = mode == "unprotected"
            ? NewInMemoryContext(loggerFactory)
            : NewNoteContext(connection, loggerFactory);
        var probe = new Probe { Id = 1 };
        context.Probes.Attach(probe);
        await using var outer = mode == "joined" ? await context.Database.BeginTransactionAsync() : null;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(async token =>
        {
            probe.Armed = true; // the restore reads every tracked value, so it throws
            await Task.Yield();
            throw new InvalidOperationException("work failed");
        }));

        probe.Armed = false;
        Assert.Equal("work failed", failure.Message);
        Assert.Equal(EntityState.Detached, context.Entry(probe).State);
        Assert.Contains(3305, log.EventIds);
    }

    [Fact]
    public async Task InTransaction_ShouldClearTheTrackerAndKeepTheValue_WhenTheRestoreFailsAfterADiscard()
    {
        var log = new EventLog();
        using var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(log));
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection, loggerFactory);
        var probe = new Probe { Id = 1 };
        context.Probes.Attach(probe);

        int value = await context.InTransactionAsync(
            async token =>
            {
                probe.Armed = true;
                await Task.Yield();
                return 5;
            },
            keep: _ => false);

        probe.Armed = false;
        Assert.Equal(5, value);
        Assert.Equal(EntityState.Detached, context.Entry(probe).State);
        Assert.Contains(3305, log.EventIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InTransaction_ShouldDetachTheWork_EvenWhenTheDiscardRollbackFails(bool joined)
    {
        var failing = new FailingRollbackInterceptor();
        await using var connection = await OpenAsync();
        await using var context = NewNoteContext(connection, interceptor: failing);
        await using var outer = joined ? await context.Database.BeginTransactionAsync() : null;
        var note = new Note { Text = "discarded" };

        await Assert.ThrowsAsync<TimeoutException>(() => context.InTransactionAsync(
            async token =>
            {
                context.Notes.Add(note);
                await context.SaveChangesAsync(token);
                failing.Fail = true;
                return 1;
            },
            keep: _ => false));

        failing.Fail = false;
        Assert.Equal(EntityState.Detached, context.Entry(note).State);
    }

    [Fact]
    public async Task InTransaction_ShouldRefuseToJoin_WhenTheTransactionHasNoSavepoints()
    {
        await using var connection = await OpenAsync();
        await using var context = new NoteContext(new DbContextOptionsBuilder<NoteContext>()
            .UseSqlite(connection)
            .ReplaceService<IRelationalTransactionFactory, NoSavepointTransactionFactory>()
            .Options);
        await using var outer = await context.Database.BeginTransactionAsync();
        Assert.False(outer.SupportsSavepoints);
        bool ran = false;

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => context.InTransactionAsync(token =>
        {
            ran = true;
            return Task.FromResult(1);
        }));

        Assert.False(ran);
        Assert.Contains("savepoints", failure.Message);
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var context = NewNoteContext(connection);
        await context.Database.EnsureCreatedAsync();
        return connection;
    }

    private static NoteContext NewNoteContext(
        SqliteConnection connection, ILoggerFactory? loggerFactory = null, IInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<NoteContext>().UseSqlite(connection);
        if (loggerFactory is not null)
        {
            builder.UseLoggerFactory(loggerFactory);
        }
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }
        return new NoteContext(builder.Options);
    }

    private static NoteContext NewInMemoryContext(ILoggerFactory? loggerFactory = null)
    {
        var builder = new DbContextOptionsBuilder<NoteContext>().UseInMemoryDatabase(Guid.NewGuid().ToString());
        if (loggerFactory is not null)
        {
            builder.UseLoggerFactory(loggerFactory);
        }
        return new NoteContext(builder.Options);
    }

    private static Widget Widget(string name)
    {
        return new Widget
        {
            Id = Guid.NewGuid(),
            Name = name,
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch
        };
    }

    private sealed class Note
    {
        public int Id { get; set; }

        public string Text { get; set; } = string.Empty;
    }

    /// <summary>Throws from its getter once armed, so reading the tracked values (a restore does) fails on demand.</summary>
    private sealed class Probe
    {
        private string _stored = string.Empty;

        [NotMapped]
        public bool Armed { get; set; }

        public int Id { get; set; }

        public string Text
        {
            get => Armed ? throw new NotSupportedException("restore trap") : _stored;
            set => _stored = value;
        }
    }

    private sealed class NoteContext(DbContextOptions<NoteContext> options) : DbContext(options)
    {
        public DbSet<Note> Notes => Set<Note>();

        public DbSet<Probe> Probes => Set<Probe>();
    }

    /// <summary>Fails a rollback, whole or to a savepoint, once armed, as a dropped connection would.</summary>
    private sealed class FailingRollbackInterceptor : DbTransactionInterceptor
    {
        public bool Fail { get; set; }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            Fail ? throw new TimeoutException("the rollback timed out") : base.TransactionRollingBackAsync(transaction, eventData, result, cancellationToken);

        public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            Fail ? throw new TimeoutException("the savepoint rollback timed out") : base.RollingBackToSavepointAsync(transaction, eventData, result, cancellationToken);
    }

    private sealed class SavepointRecorder : DbTransactionInterceptor
    {
        public List<string> Events { get; } = [];

        public override Task CreatedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
        {
            Events.Add("created");
            return base.CreatedSavepointAsync(transaction, eventData, cancellationToken);
        }

        public override Task ReleasedSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
        {
            Events.Add("released");
            return base.ReleasedSavepointAsync(transaction, eventData, cancellationToken);
        }

        public override Task RolledBackToSavepointAsync(DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
        {
            Events.Add("rolled-back");
            return base.RolledBackToSavepointAsync(transaction, eventData, cancellationToken);
        }
    }

    /// <summary>Hands out transactions that report no savepoint support, as a provider without savepoints would.</summary>
    private sealed class NoSavepointTransactionFactory(RelationalTransactionFactoryDependencies dependencies) : RelationalTransactionFactory(dependencies)
    {
        public override RelationalTransaction Create(
            IRelationalConnection connection,
            DbTransaction transaction,
            Guid transactionId,
            IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger,
            bool transactionOwned) =>
            new NoSavepointTransaction(connection, transaction, transactionId, logger, transactionOwned, Dependencies.SqlGenerationHelper);
    }

    private sealed class NoSavepointTransaction(
        IRelationalConnection connection,
        DbTransaction transaction,
        Guid transactionId,
        IDiagnosticsLogger<DbLoggerCategory.Database.Transaction> logger,
        bool transactionOwned,
        ISqlGenerationHelper sqlGenerationHelper)
        : RelationalTransaction(connection, transaction, transactionId, logger, transactionOwned, sqlGenerationHelper)
    {
        public override bool SupportsSavepoints => false;
    }
}
