using System.Text;
using Npgsql;

namespace WoD.Sdk.Beta.Be.Data.Notifications;

/// <summary>Sends a notification through its own pooled data source, outside any caller transaction.</summary>
/// <param name="options">The shared database.</param>
internal sealed class PostgresNotificationSender(PostgresNotificationOptions options) : IPostgresNotificationSender, IAsyncDisposable
{
    private readonly Lock _gate = new();
    private NpgsqlDataSource? _dataSource;
    private bool _disposed;

    /// <inheritdoc />
    public async Task SendAsync(string channel, string payload, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(payload);
        if (Encoding.UTF8.GetByteCount(payload) > PostgresNotificationConstants.MaxPayloadBytes)
        {
            throw new ArgumentException("The payload exceeds PostgreSQL's notification limit.", nameof(payload));
        }

        NpgsqlCommand command = DataSource().CreateCommand("SELECT pg_notify(@channel, @payload)");
        await using (command.ConfigureAwait(false))
        {
            command.Parameters.AddWithValue("channel", channel);
            command.Parameters.AddWithValue("payload", payload);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        NpgsqlDataSource? dataSource;
        lock (_gate)
        {
            _disposed = true;
            dataSource = _dataSource;
            _dataSource = null;
        }

        if (dataSource is not null)
        {
            await dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }

    private NpgsqlDataSource DataSource()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _dataSource ??= NpgsqlDataSource.Create(options.ConnectionString);
        }
    }
}
