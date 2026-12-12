using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using WoD.Sdk.Beta.Be.Data.EntityFrameworkCore;
using WoD.Sdk.Beta.Be.Data.Notifications.BackgroundServices;
using WoD.Sdk.Beta.Be.Foundation.Options;

namespace WoD.Sdk.Beta.Be.Data.Notifications;

/// <summary>Provides registration for the one PostgreSQL notification connection each host keeps.</summary>
public static class PostgresNotificationServiceCollectionExtensions
{
    /// <summary>Registers the listener, the sender and the options once; each configure is applied.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Sets the connection string and the reconnect delay.</param>
    /// <remarks>
    ///   - without a connection string, it uses the database registered by <c>AddPostgresPersistence</c>
    ///   - the listener connects only when a handler is registered
    /// </remarks>
    public static IServiceCollection AddPostgresNotifications(
        this IServiceCollection services,
        Action<PostgresNotificationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (!services.Any(static descriptor => descriptor.ServiceType == typeof(Registered)))
        {
            services.AddSingleton(new Registered());
            services.AddValidatedOptions<PostgresNotificationOptions>(
                configure: null,
                static builder => builder
                    .Validate(static options => !string.IsNullOrWhiteSpace(options.ConnectionString), "PostgresNotifications: ConnectionString is required without registered persistence.")
                    .Validate(static options => options.ReconnectDelay > TimeSpan.Zero, "PostgresNotifications: ReconnectDelay must be positive."));
            services.AddOptions<PostgresNotificationOptions>()
                .PostConfigure<IServiceProvider>(static (options, provider) =>
                {
                    if (string.IsNullOrWhiteSpace(options.ConnectionString) && provider.GetService<DatabaseSettings>() is { } database)
                        options.ConnectionString = database.ConnectionString;
                });
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IPostgresNotificationSender, PostgresNotificationSender>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PostgresNotificationListenerBackgroundService>());
        }

        if (configure is not null)
        {
            services.Configure(configure);
        }

        return services;
    }

    /// <summary>Adds a handler; calls <see cref="AddPostgresNotifications"/>.</summary>
    /// <typeparam name="THandler">The handler; one instance per host receives its channel's payloads.</typeparam>
    /// <param name="services">The service collection to configure.</param>
    public static IServiceCollection AddPostgresNotificationHandler<THandler>(this IServiceCollection services)
        where THandler : class, IPostgresNotificationHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddPostgresNotifications();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostgresNotificationHandler, THandler>());
        return services;
    }

    private sealed class Registered;
}
