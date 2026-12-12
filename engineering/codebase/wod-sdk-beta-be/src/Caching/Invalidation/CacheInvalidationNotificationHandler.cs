using Microsoft.Extensions.Logging;
using WoD.Sdk.Beta.Be.Data.Notifications;

namespace WoD.Sdk.Beta.Be.Caching.Invalidation;

/// <summary>Routes the invalidation channel's payloads to the host's <see cref="ICacheInvalidationHandler"/>.</summary>
/// <remarks>
///   - every (re)subscription evicts the local tier, since notifications sent while disconnected are lost
///   - an unknown payload is ignored and logged
/// </remarks>
internal sealed partial class CacheInvalidationNotificationHandler : IPostgresNotificationHandler
{
    private readonly ICacheInvalidationHandler _handler;
    private readonly ILogger<CacheInvalidationNotificationHandler> _logger;

    /// <summary>Creates the handler over the configured channel.</summary>
    /// <param name="options">The channel.</param>
    /// <param name="handler">The local eviction handler.</param>
    /// <param name="logger">The logger for unknown payloads.</param>
    public CacheInvalidationNotificationHandler(
        PostgresCacheInvalidationOptions options,
        ICacheInvalidationHandler handler,
        ILogger<CacheInvalidationNotificationHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(logger);
        Channel = options.Channel;
        _handler = handler;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Channel { get; }

    /// <inheritdoc />
    public ValueTask OnSubscribedAsync(CancellationToken cancellationToken) =>
        _handler.InvalidateLocalAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask HandleAsync(string payload, CancellationToken cancellationToken)
    {
        if (payload.StartsWith(CacheInvalidationConstants.KeyPrefix, StringComparison.Ordinal))
        {
            return _handler.InvalidateKeyAsync(payload[CacheInvalidationConstants.KeyPrefix.Length..], cancellationToken);
        }

        if (payload.StartsWith(CacheInvalidationConstants.TagPrefix, StringComparison.Ordinal))
        {
            return _handler.InvalidateTagAsync(payload[CacheInvalidationConstants.TagPrefix.Length..], cancellationToken);
        }

        LogUnknownPayload(Channel);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(EventId = 9003, Level = LogLevel.Warning, Message = "Ignored a cache invalidation on {Channel} with an unknown payload")]
    private partial void LogUnknownPayload(string channel);
}
