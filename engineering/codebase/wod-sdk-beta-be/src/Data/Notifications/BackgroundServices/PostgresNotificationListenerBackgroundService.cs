using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace WoD.Sdk.Beta.Be.Data.Notifications.BackgroundServices;

/// <summary>Runs one PostgreSQL LISTEN connection for every handler channel and hands each notification to its channel's handlers.</summary>
/// <remarks>
///   - every successful subscription runs each handler's <c>OnSubscribedAsync</c> before any payload, since notifications sent while disconnected are lost
///   - any failure, a lost connection or a failing subscription callback included, is logged and retried after the reconnect delay; it never stops the host
///   - a handler that fails a payload, one that throws its own cancellation included, is logged and the next handler and payload still run; only the host's shutdown stops the loop
///   - notifications read while the LISTEN commands ran are handled before the first wait; a channel with no handler is ignored
/// </remarks>
public sealed partial class PostgresNotificationListenerBackgroundService : BackgroundService
{
    private readonly PostgresNotificationOptions _options;
    private readonly ILookup<string, IPostgresNotificationHandler> _handlers;
    private readonly string[] _channels;
    private readonly TimeProvider _clock;
    private readonly ILogger<PostgresNotificationListenerBackgroundService> _logger;

    /// <summary>Creates the loop over the configured database and the registered handlers.</summary>
    /// <param name="options">The connection and reconnect delay.</param>
    /// <param name="handlers">The handlers; their distinct channels are the ones listened on.</param>
    /// <param name="clock">The clock that paces reconnects.</param>
    /// <param name="logger">The logger for connection and handler faults.</param>
    public PostgresNotificationListenerBackgroundService(
        PostgresNotificationOptions options,
        IEnumerable<IPostgresNotificationHandler> handlers,
        TimeProvider clock,
        ILogger<PostgresNotificationListenerBackgroundService> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handlers);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _handlers = handlers.ToLookup(static handler => handler.Channel, StringComparer.Ordinal);
        _channels = [.. _handlers.Select(static group => group.Key)];
        _clock = clock;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_channels.Length == 0)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ListenAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogListenerLost(exception, string.Join(", ", _channels));
            }

            try
            {
                await Task.Delay(_options.ReconnectDelay, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task ListenAsync(CancellationToken stoppingToken)
    {
        var builder = new NpgsqlConnectionStringBuilder(_options.ConnectionString) { KeepAlive = 30 };
        if (string.IsNullOrWhiteSpace(builder.ApplicationName))
        {
            builder.ApplicationName = PostgresNotificationConstants.ListenerApplicationName;
        }

        var pending = new ConcurrentQueue<(string Channel, string Payload)>();
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            connection.Notification += (_, notification) => pending.Enqueue((notification.Channel, notification.Payload));
            await connection.OpenAsync(stoppingToken).ConfigureAwait(false);
            foreach (string channel in _channels)
            {
                var listen = new NpgsqlCommand($"LISTEN \"{channel.Replace("\"", "\"\"", StringComparison.Ordinal)}\"", connection);
                await using (listen.ConfigureAwait(false))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }
            }

            foreach (IPostgresNotificationHandler handler in _handlers.SelectMany(static group => group))
            {
                await handler.OnSubscribedAsync(stoppingToken).ConfigureAwait(false);
            }

            LogListening(string.Join(", ", _channels));
            while (true)
            {
                // Drain first: the LISTEN commands read notifications that arrived while they ran, and the wait below returns only on a new one.
                while (pending.TryDequeue(out (string Channel, string Payload) notification))
                {
                    await DispatchAsync(notification.Channel, notification.Payload, stoppingToken).ConfigureAwait(false);
                }

                await connection.WaitAsync(stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task DispatchAsync(string channel, string payload, CancellationToken stoppingToken)
    {
        foreach (IPostgresNotificationHandler handler in _handlers[channel])
        {
            try
            {
                await handler.HandleAsync(payload, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!(exception is OperationCanceledException && stoppingToken.IsCancellationRequested))
            {
                LogHandlerFailed(exception, channel);
            }
        }
    }

    [LoggerMessage(EventId = 9021, Level = LogLevel.Information, Message = "Listening for notifications on {Channels}")]
    private partial void LogListening(string channels);

    [LoggerMessage(EventId = 9022, Level = LogLevel.Warning, Message = "Notification listener on {Channels} lost its connection; reconnecting")]
    private partial void LogListenerLost(Exception exception, string channels);

    [LoggerMessage(EventId = 9024, Level = LogLevel.Error, Message = "A notification handler failed a payload on {Channel}")]
    private partial void LogHandlerFailed(Exception exception, string channel);
}
