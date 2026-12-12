using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WoD.Sdk.Beta.Be.Data.Notifications;
using WoD.Sdk.Beta.Be.Foundation.Options;

namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Provides registration for relaying person-operation signals between replicas over PostgreSQL notifications.</summary>
public static class PostgresPersonOperationRelayServiceCollectionExtensions
{
    /// <summary>Registers the tracker and the relay that sends each signal to every other replica on the database, and the handler that applies theirs.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Sets the channel.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    /// <remarks>
    ///   - rides the host's one notification connection; set its connection string and reconnect delay through <c>AddPostgresNotifications</c>
    ///   - without a connection string, it uses the database registered by <c>AddPostgresPersistence</c>
    ///   - call it on every replica, beside <c>AddPersonOperations</c> in either order
    ///   - a signal sent while a replica's connection is down is lost to it
    /// </remarks>
    public static IServiceCollection AddPostgresPersonOperationRelay(
        this IServiceCollection services,
        Action<PostgresPersonOperationRelayOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddValidatedOptions(
            configure,
            static builder => builder
                .Validate(static options => !string.IsNullOrWhiteSpace(options.Channel), "PersonOperationRelay: Channel is required."));
        services.AddPersonOperations();
        services.TryAddSingleton<PersonOperationRelayOrigin>();
        services.Replace(ServiceDescriptor.Singleton<IPersonOperationSignalRelay, PostgresPersonOperationSignalRelay>());
        services.AddPostgresNotificationHandler<PersonOperationNotificationHandler>();
        return services;
    }
}
