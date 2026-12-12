using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using WoD.Sdk.Beta.Be.Data.Abstractions;
using WoD.Sdk.Beta.Be.Data.Sessions;
using WoD.Sdk.Beta.Be.Data.Tests.Harness;
using WoD.Sdk.Beta.Be.Testing.Data.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Data.Tests.Tests;

/// <summary>A commit that throws leaves the outcome unknown, and a transaction swapped under the session is refused; neither claims a rollback or runs a hook. Disposal never throws.</summary>
[Collection(DataTestCollection.Name)]
public sealed class DataSessionFailurePathTests(DataTestDb testDb)
    : RelationalTestBase<DataTestDb, DataTestDbContext>(testDb)
{
    [Fact]
    public async Task Complete_ShouldFaultWithoutClaimingARollback_WhenTheCommitThrowsAfterReachingTheServer()
    {
        await using var provider = Build(new LostAcknowledgmentInterceptor());
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IDataSession>();
        var context = scope.ServiceProvider.GetRequiredService<DataTestDbContext>();
        bool committedHook = false;
        bool rolledBackHook = false;
        var unit = await session.BeginAsync();
        context.Widgets.Add(Widget("committed-on-the-server"));
        await session.OnCommittedAsync(_ => { committedHook = true; return ValueTask.CompletedTask; });
        session.OnRolledBack(_ => { rolledBackHook = true; return ValueTask.CompletedTask; });

        await Assert.ThrowsAsync<TimeoutException>(() => unit.CompleteAsync().AsTask());
        await unit.DisposeAsync();

        // The outcome is unknown: the session stays faulted, runs neither list and refuses new work.
        Assert.Equal(DataSessionState.Faulted, session.State);
        Assert.Equal(0, session.Depth);
        Assert.False(committedHook);
        Assert.False(rolledBackHook);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync().AsTask());
        await session.DisposeAsync();
        Assert.False(rolledBackHook);
        await using var observer = TestDb.NewContext();
        Assert.Equal("committed-on-the-server", (await observer.Widgets.SingleAsync()).Name);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("nested-begin")]
    [InlineData("lease")]
    public async Task Session_ShouldRefuseAndFault_WhenAForeignTransactionReplacedItsOwn(string operation)
    {
        await using var provider = Build(null);
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IDataSession>();
        var context = scope.ServiceProvider.GetRequiredService<DataTestDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        bool rolledBackHook = false;
        await using var unit = await session.BeginAsync();
        context.Widgets.Add(Widget("never-saved"));
        session.OnRolledBack(_ => { rolledBackHook = true; return ValueTask.CompletedTask; });
        await context.Database.RollbackTransactionAsync();
        await using var foreign = await context.Database.BeginTransactionAsync();

        Task attempt = operation switch
        {
            "complete" => unit.CompleteAsync().AsTask(),
            "nested-begin" => session.BeginAsync().AsTask(),
            _ => session.OpenConnectionAsync(factory).AsTask(),
        };
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => attempt);

        Assert.Contains("outside its owning unit", failure.Message);
        Assert.Equal(DataSessionState.Faulted, session.State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.BeginAsync().AsTask());
        await foreign.RollbackAsync();
        await unit.DisposeAsync();
        Assert.False(rolledBackHook, "an unknown transaction is never reported as rolled back");
        await using var observer = TestDb.NewContext();
        Assert.Empty(await observer.Widgets.ToListAsync());
    }

    [Fact]
    public async Task DisposeAsync_ShouldLogAndNotThrow_WhenTheRollbackFails()
    {
        var log = new EventLog();
        await using var provider = Build(new FailingRollbackInterceptor(), log);
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IDataSession>();
        bool rolledBackHook = false;
        _ = await session.BeginAsync();
        session.OnRolledBack(_ => { rolledBackHook = true; return ValueTask.CompletedTask; });

        await session.DisposeAsync();

        Assert.Equal(DataSessionState.Disposed, session.State);
        Assert.Contains(3301, log.EventIds);
        Assert.True(rolledBackHook);
    }

    [Fact]
    public async Task DisposeAsync_ShouldLogAndNotThrow_WhenAnOperationIsStillRunning()
    {
        var hold = new HoldingBeginInterceptor();
        var log = new EventLog();
        await using var provider = Build(hold, log);
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IDataSession>();
        Task<IDataUnit> begin = session.BeginAsync().AsTask();
        await hold.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        await session.DisposeAsync();

        Assert.Contains(3304, log.EventIds);
        Assert.Equal(DataSessionState.Idle, session.State);
        hold.Release();
        await using var unit = await begin.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DataSessionState.Active, session.State);
    }

    [Fact]
    public async Task NestedAbandon_ShouldClearTheTrackerAndLog_WhenTheRestoreFails()
    {
        var log = new EventLog();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(log));
        services.AddDbContext<TrapContext>(TestDb.ApplyProvider);
        services.AddDataSession<TrapContext>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
        await using var scope = provider.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<IDataSession>();
        var context = scope.ServiceProvider.GetRequiredService<TrapContext>();
        await using var outer = await session.BeginAsync();
        var trap = new Trap { Id = 1 };
        context.Traps.Attach(trap);

        await using (var inner = await session.BeginAsync())
        {
            trap.Armed = true; // the restore reads every tracked value, so it throws
            await inner.AbandonAsync();
        }

        trap.Armed = false;
        Assert.Contains(3305, log.EventIds);
        Assert.Equal(EntityState.Detached, context.Entry(trap).State);
        Assert.Equal(DataSessionState.Active, session.State);
    }

    private ServiceProvider Build(IInterceptor? interceptor, ILoggerProvider? log = null)
    {
        var services = new ServiceCollection();
        if (log is not null)
        {
            services.AddLogging(logging => logging.AddProvider(log));
        }
        services.AddDbContext<DataTestDbContext>(builder =>
        {
            TestDb.ApplyProvider(builder);
            if (interceptor is not null)
            {
                builder.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton(_ => NpgsqlDataSource.Create(TestDb.ConnectionString));
        services.AddSingleton<IDbConnectionFactory>(provider =>
            new DataSourceConnectionFactory(provider.GetRequiredService<NpgsqlDataSource>()));
        services.AddDataSession<DataTestDbContext>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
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

    /// <summary>Throws once the server has committed, as a connection lost before the acknowledgment arrives would.</summary>
    private sealed class LostAcknowledgmentInterceptor : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default) =>
            throw new TimeoutException("the commit acknowledgment was lost");
    }

    /// <summary>Fails the rollback before it reaches the server, as a timed-out or dropped connection would.</summary>
    private sealed class FailingRollbackInterceptor : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            throw new TimeoutException("the rollback timed out");
    }

    /// <summary>Holds a transaction start open, so one session operation stays in flight until released.</summary>
    private sealed class HoldingBeginInterceptor : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _gate.TrySetResult();

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection,
            TransactionStartingEventData eventData,
            InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _gate.Task.ConfigureAwait(false);
            return result;
        }
    }

    /// <summary>Throws from its getter once armed, so reading the tracked values (a restore does) fails on demand.</summary>
    private sealed class Trap
    {
        private string _stored = string.Empty;

        [NotMapped]
        public bool Armed { get; set; }

        public int Id { get; set; }

        public string Name
        {
            get => Armed ? throw new NotSupportedException("restore trap") : _stored;
            set => _stored = value;
        }
    }

    private sealed class TrapContext(DbContextOptions<TrapContext> options) : DbContext(options)
    {
        public DbSet<Trap> Traps => Set<Trap>();
    }
}
