using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace WoD.Sdk.Beta.Be.Jobs.Core.Leases;

/// <summary>Holds each lease as a PostgreSQL session advisory lock on one dedicated, unpooled connection, so the server frees every lease when this host's connection ends.</summary>
/// <remarks>
///   - every call runs under one gate; the connection opens lazily
///   - before a hold, a live connection answers <c>SELECT 1</c> within the alive-check timeout; otherwise it is dropped and every held name is forgotten
///   - a lease name maps to the lock's second key by hash, so two names that collide share one holder and never run twice
/// </remarks>
internal sealed class PostgresSingleRunnerLease(PostgresSingleRunnerLeaseOptions options, ILogger<PostgresSingleRunnerLease> logger)
    : ISingleRunnerLease, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private NpgsqlConnection? _connection;
    private bool _disposed;

    /// <inheritdoc />
    public async ValueTask<bool> TryHoldAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NpgsqlConnection connection = await LiveConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (_held.Contains(name))
            {
                return true;
            }

            try
            {
                bool granted = await RunLockAsync(connection, "pg_try_advisory_lock", name, cancellationToken).ConfigureAwait(false);
                if (granted)
                {
                    _held.Add(name);
                }

                return granted;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                DropConnection();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask ReleaseAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connection is null || !_held.Remove(name))
            {
                return;
            }

            try
            {
                await RunLockAsync(_connection, "pg_advisory_unlock", name, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The server frees every lock of a closed session, so a failed unlock ends them all.
                DropConnection();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            DropConnection();
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }

    private static async Task<bool> RunLockAsync(NpgsqlConnection connection, string function, string name, CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand($"SELECT {function}(@class, @key)", connection);
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.Add(new NpgsqlParameter<int>("class", SingleRunnerLeaseConstants.AdvisoryLockClass));
            command.Parameters.Add(new NpgsqlParameter<int>("key", BinaryPrimitives.ReadInt32BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(name)))));
            return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }
    }

    private async Task<NpgsqlConnection> LiveConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is not null)
        {
            if (await IsAliveAsync(_connection, cancellationToken).ConfigureAwait(false))
            {
                return _connection;
            }

            logger.LeaseConnectionLost(_held.Count);
            DropConnection();
        }

        var builder = new NpgsqlConnectionStringBuilder(options.ConnectionString) { Pooling = false, KeepAlive = 30 };
        if (string.IsNullOrWhiteSpace(builder.ApplicationName))
        {
            builder.ApplicationName = SingleRunnerLeaseConstants.ApplicationName;
        }

        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _connection = connection;
        return connection;
    }

    private async Task<bool> IsAliveAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        if (connection.State != ConnectionState.Open)
        {
            return false;
        }

        using CancellationTokenSource check = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        check.CancelAfter(options.AliveCheckTimeout);
        try
        {
            var command = new NpgsqlCommand("SELECT 1", connection);
            await using (command.ConfigureAwait(false))
            {
                await command.ExecuteScalarAsync(check.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private void DropConnection()
    {
        _held.Clear();
        NpgsqlConnection? connection = _connection;
        _connection = null;
        connection?.Dispose();
    }
}
