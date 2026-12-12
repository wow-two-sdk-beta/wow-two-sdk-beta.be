using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using WoD.Sdk.Beta.Be.Data.EntityFrameworkCore.Tracking;
using WoD.Sdk.Beta.Be.Data.Sessions;

namespace WoD.Sdk.Beta.Be.Data.EntityFrameworkCore.Transactions;

/// <summary>Extends a DbContext with one atomic unit of work that joins the current transaction or begins its own.</summary>
/// <remarks>Described in <c>Data/EntityFrameworkCore/Transactions/transactions.md</c>.</remarks>
public static class DbContextTransactionExtensions
{
    private static int _savepointSequence;

    /// <summary>Runs <paramref name="work"/> atomically: in its own transaction, or in a savepoint of the current one.</summary>
    /// <param name="context">The context whose transaction the work joins or begins.</param>
    /// <param name="work">The work; repeatable, because a retrying execution strategy reruns an owned unit.</param>
    /// <param name="keep">Decides from the value whether to commit; null commits every value. A false keep rolls back and still returns the value.</param>
    /// <param name="cancellationToken">Cancels the work and its commit.</param>
    /// <exception cref="InvalidOperationException">An ambient TransactionScope is active, the joined transaction has no savepoints, or the context has unsaved changes and no transaction to join.</exception>
    public static async Task<T> InTransactionAsync<T>(
        this DbContext context,
        Func<CancellationToken, Task<T>> work,
        Func<T, bool>? keep = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(work);
        if (!context.Database.IsRelational())
        {
            return await RunUnprotectedAsync(context, work, keep, cancellationToken).ConfigureAwait(false);
        }
        if (System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException("InTransactionAsync cannot join an ambient TransactionScope.");
        }
        IDbContextTransaction? current = context.Database.CurrentTransaction;
        if (current is not null)
        {
            return await RunInSavepointAsync(context, current, work, keep, cancellationToken).ConfigureAwait(false);
        }
        RefuseUnsavedChanges(context);
        return await context.Database.CreateExecutionStrategy()
            .ExecuteAsync(token => RunOwnedAsync(context, work, keep, token), cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Runs <paramref name="work"/> atomically; an exception rolls it back.</summary>
    /// <param name="context">The context whose transaction the work joins or begins.</param>
    /// <param name="work">The work; repeatable, because a retrying execution strategy reruns an owned unit.</param>
    /// <param name="cancellationToken">Cancels the work and its commit.</param>
    public static async Task InTransactionAsync(
        this DbContext context,
        Func<CancellationToken, Task> work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        await context.InTransactionAsync<bool>(
            async token =>
            {
                await work(token).ConfigureAwait(false);
                return true;
            },
            null,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T> RunOwnedAsync<T>(
        DbContext context, Func<CancellationToken, Task<T>> work, Func<T, bool>? keep, CancellationToken cancellationToken)
    {
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        T value;
        try
        {
            value = await work(cancellationToken).ConfigureAwait(false);
            if (keep is null || keep(value))
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return value;
            }
        }
        catch
        {
            await TryAsync(() => transaction.RollbackAsync(CancellationToken.None)).ConfigureAwait(false);
            RestoreOrClear(context, checkpoint);
            throw;
        }
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            RestoreOrClear(context, checkpoint);
        }
        return value;
    }

    private static async Task<T> RunInSavepointAsync<T>(
        DbContext context,
        IDbContextTransaction transaction,
        Func<CancellationToken, Task<T>> work,
        Func<T, bool>? keep,
        CancellationToken cancellationToken)
    {
        if (!transaction.SupportsSavepoints)
        {
            throw new InvalidOperationException("The provider does not support savepoints, so InTransactionAsync cannot join the current transaction.");
        }
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        string savepoint = "sdk_tx_" + Interlocked.Increment(ref _savepointSequence).ToString(CultureInfo.InvariantCulture);
        await transaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        T value;
        try
        {
            value = await work(cancellationToken).ConfigureAwait(false);
            if (keep is null || keep(value))
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
                return value;
            }
        }
        catch
        {
            await TryAsync(async () =>
            {
                await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
                await transaction.ReleaseSavepointAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            }).ConfigureAwait(false);
            RestoreOrClear(context, checkpoint);
            throw;
        }
        try
        {
            await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            await transaction.ReleaseSavepointAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            RestoreOrClear(context, checkpoint);
        }
        return value;
    }

    private static async Task<T> RunUnprotectedAsync<T>(
        DbContext context, Func<CancellationToken, Task<T>> work, Func<T, bool>? keep, CancellationToken cancellationToken)
    {
        RefuseUnsavedChanges(context);
        var checkpoint = ChangeTrackerCheckpoint.Capture(context);
        T value;
        try
        {
            value = await work(cancellationToken).ConfigureAwait(false);
            if (keep is null || keep(value))
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return value;
            }
        }
        catch
        {
            RestoreOrClear(context, checkpoint);
            throw;
        }
        RestoreOrClear(context, checkpoint);
        return value;
    }

    private static void RefuseUnsavedChanges(DbContext context)
    {
        if (context.ChangeTracker.HasChanges())
        {
            throw new InvalidOperationException(
                "InTransactionAsync cannot start its own unit while the context has unsaved changes: call SaveChanges first or discard them, or a rollback would drop them.");
        }
    }

    private static void RestoreOrClear(DbContext context, ChangeTrackerCheckpoint checkpoint)
    {
        try
        {
            checkpoint.Restore();
        }
        catch (Exception exception)
        {
            context.ChangeTracker.Clear();
            LoggerFor(context).TrackerRestoreFailed(exception);
        }
    }

    private static ILogger LoggerFor(DbContext context)
    {
        var factory = ((IInfrastructure<IServiceProvider>)context).Instance.GetService(typeof(ILoggerFactory)) as ILoggerFactory;
        return factory?.CreateLogger(typeof(DbContextTransactionExtensions).FullName!) ?? NullLogger.Instance;
    }

    private static async Task TryAsync(Func<Task> cleanup)
    {
        try
        {
            await cleanup().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller rethrows the original failure; a rollback that fails too only matters through it.
        }
    }
}
