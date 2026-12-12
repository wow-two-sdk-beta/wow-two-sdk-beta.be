using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>Throws a transient <see cref="NpgsqlException"/> on the first command whose text matches, as a dropped connection does, then lets every later command through.</summary>
/// <param name="matches">Whether a command text is the one to fail.</param>
public sealed class TransientFaultInterceptor(Func<string, bool> matches) : DbCommandInterceptor
{
    private int _armed = 1;
    private int _fired;

    /// <summary>Gets how many times the fault was thrown.</summary>
    public int Fired => _fired;

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        MaybeFail(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        MaybeFail(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        MaybeFail(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        MaybeFail(command);
        return ValueTask.FromResult(result);
    }

    private void MaybeFail(DbCommand command)
    {
        if (!matches(command.CommandText) || Interlocked.Exchange(ref _armed, 0) == 0)
            return;

        Interlocked.Increment(ref _fired);
        throw new NpgsqlException("transient fault", new IOException("connection reset by peer")); // an inner IOException is what makes Npgsql report it transient
    }
}
