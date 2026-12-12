using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WoD.Sdk.Beta.Be.Caching.Memory;
using WoD.Sdk.Beta.Be.Data.Notifications;
using WoD.Sdk.Beta.Be.Foundation.Options;

namespace WoD.Sdk.Beta.Be.Caching.Invalidation;

/// <summary>Provides registration for cross-host cache invalidation over PostgreSQL notifications.</summary>
public static class CacheInvalidationServiceCollectionExtensions
{
    /// <summary>Registers the handler that evicts local cache entries when any host commits an invalidation.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Sets the channel.</param>
    /// <remarks>
    ///   - rides the host's one notification connection; set its connection string and reconnect delay through <c>AddPostgresNotifications</c>
    ///   - without a connection string, it listens on the database registered by <c>AddPostgresPersistence</c>
    ///   - the default handler evicts through <c>ICacheRepository</c>; register another <see cref="ICacheInvalidationHandler"/> first to replace it
    ///   - a reconnect evicts this host's in-process entries only; give cached entries a lifetime to bound the shared tier's staleness
    /// </remarks>
    public static IServiceCollection AddPostgresCacheInvalidation(
        this IServiceCollection services,
        Action<PostgresCacheInvalidationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddValidatedOptions(
            configure,
            static builder => builder
                .Validate(static options => !string.IsNullOrWhiteSpace(options.Channel), "CacheInvalidation: Channel is required."));
        services.TryAddSingleton<ICacheInvalidationHandler, CacheRepositoryInvalidationHandler>();
        services.AddPostgresNotificationHandler<CacheInvalidationNotificationHandler>();
        return services;
    }

    /// <summary>Evicts invalidated entries from the host's <c>IMemoryCache</c> instead of <c>ICacheRepository</c>.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <remarks>
    ///   - for hosts that cache live objects in memory, where serializing through HybridCache costs more than it saves
    ///   - tag notifications evict the entries written through <see cref="IMemoryCacheTags"/>; it is registered here
    ///   - call before or after <see cref="AddPostgresCacheInvalidation"/>; it replaces the default handler either way
    /// </remarks>
    public static IServiceCollection AddMemoryCacheInvalidationHandler(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddMemoryCacheTags();
        services.Replace(ServiceDescriptor.Singleton<ICacheInvalidationHandler, MemoryCacheInvalidationHandler>());
        return services;
    }
}
