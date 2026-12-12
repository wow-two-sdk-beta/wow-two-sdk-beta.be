namespace WoD.Sdk.Beta.Be.Caching.Invalidation;

/// <summary>Holds options for receiving cache invalidations over a PostgreSQL notification channel.</summary>
/// <remarks>The connection and the reconnect delay belong to <c>PostgresNotificationOptions</c>, shared by every channel.</remarks>
public sealed record PostgresCacheInvalidationOptions
{
    /// <summary>Gets or sets the notification channel. Defaults to <see cref="CacheInvalidationConstants.DefaultChannel"/>.</summary>
    public string Channel { get; set; } = CacheInvalidationConstants.DefaultChannel;
}
