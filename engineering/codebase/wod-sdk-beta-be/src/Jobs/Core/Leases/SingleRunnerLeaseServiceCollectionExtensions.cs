using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WoD.Sdk.Beta.Be.Data.EntityFrameworkCore;
using WoD.Sdk.Beta.Be.Foundation.Options;

namespace WoD.Sdk.Beta.Be.Jobs.Core.Leases;

/// <summary>Provides registration for the PostgreSQL single-runner lease.</summary>
public static class SingleRunnerLeaseServiceCollectionExtensions
{
    /// <summary>Registers the PostgreSQL <see cref="ISingleRunnerLease"/> and its options once; each configure is applied.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configure">Sets the connection string and the alive-check timeout.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    /// <remarks>
    ///   - without a connection string, it uses the database registered by <c>AddPostgresPersistence</c>
    ///   - the lease connects when the first job asks for a hold; periodic jobs with <see cref="PeriodicJobOptions.SingleRunner"/> use it
    /// </remarks>
    public static IServiceCollection AddPostgresSingleRunnerLease(
        this IServiceCollection services,
        Action<PostgresSingleRunnerLeaseOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (!services.Any(static descriptor => descriptor.ServiceType == typeof(Registered)))
        {
            services.AddSingleton(new Registered());
            services.AddValidatedOptions<PostgresSingleRunnerLeaseOptions>(
                configure: null,
                static builder => builder
                    .Validate(static options => !string.IsNullOrWhiteSpace(options.ConnectionString), "PostgresSingleRunnerLease: ConnectionString is required without registered persistence.")
                    .Validate(static options => options.AliveCheckTimeout > TimeSpan.Zero, "PostgresSingleRunnerLease: AliveCheckTimeout must be positive."));
            services.AddOptions<PostgresSingleRunnerLeaseOptions>()
                .PostConfigure<IServiceProvider>(static (options, provider) =>
                {
                    if (string.IsNullOrWhiteSpace(options.ConnectionString) && provider.GetService<DatabaseSettings>() is { } database)
                        options.ConnectionString = database.ConnectionString;
                });
            services.TryAddSingleton<ISingleRunnerLease, PostgresSingleRunnerLease>();
        }

        if (configure is not null)
        {
            services.Configure(configure);
        }

        return services;
    }

    private sealed class Registered;
}
