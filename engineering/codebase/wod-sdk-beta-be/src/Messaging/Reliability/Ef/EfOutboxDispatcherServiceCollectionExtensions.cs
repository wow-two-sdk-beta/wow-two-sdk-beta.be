using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WoD.Sdk.Beta.Be.Messaging.Serialization;
using WoD.Sdk.Beta.Be.Messaging.Transport;
using WoD.Sdk.Beta.Be.Foundation.Results;
using WoD.Sdk.Beta.Be.Messaging.Buses;
using WoD.Sdk.Beta.Be.Foundation.Options;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>DI registration for the EF-backed outbox dispatcher.</summary>
public static class EfOutboxDispatcherServiceCollectionExtensions
{
    /// <summary>
    /// Register the outbox dispatcher + its polling hosted service over <typeparamref name="TContext"/>, and <see cref="IOutboxRedrive"/>.
    /// Requires <c>AddEfOutbox&lt;TContext&gt;()</c> and a registered <see cref="IEventBus"/>. The claim defaults to <c>FOR UPDATE SKIP LOCKED</c>
    /// on Postgres and to an unlocked poll elsewhere; register <see cref="IOutboxClaimRepository"/> to choose another.
    /// </summary>
    /// <typeparam name="TContext">The application's DbContext.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional dispatcher options (poll interval, batch size).</param>
    public static IServiceCollection AddEfOutboxDispatcher<TContext>(
        this IServiceCollection services,
        Action<OutboxDispatcherOptions>? configure = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddValidatedOptions<OutboxDispatcherOptions>(
            configure,
            builder => builder
                .Validate(options => options.PollInterval > TimeSpan.Zero, "OutboxDispatcherOptions.PollInterval must be positive.")
                .Validate(options => options.BatchSize > 0, "OutboxDispatcherOptions.BatchSize must be positive.")
                .Validate(options => options.MaxDispatchAttempts > 0, "OutboxDispatcherOptions.MaxDispatchAttempts must be positive.")
                .Validate(options => options.MinAgeBeforePark >= TimeSpan.Zero, "OutboxDispatcherOptions.MinAgeBeforePark must not be negative.")
                .Validate(options => options.RetryBaseDelay > TimeSpan.Zero, "OutboxDispatcherOptions.RetryBaseDelay must be positive.")
                .Validate(options => options.RetryMaxDelay >= options.RetryBaseDelay, "OutboxDispatcherOptions.RetryMaxDelay must be at least RetryBaseDelay.")
                .Validate(options => options.SettleTimeout > TimeSpan.Zero, "OutboxDispatcherOptions.SettleTimeout must be positive.")
                .Validate(options => options.RetentionPeriod > TimeSpan.Zero, "OutboxDispatcherOptions.RetentionPeriod must be positive.")
                .Validate(options => options.PruneInterval > TimeSpan.Zero, "OutboxDispatcherOptions.PruneInterval must be positive."));

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<OutboxEventPublisher>();
        services.TryAddSingleton<IOutboxClaimRepository, ProviderOutboxClaimRepository>();
        services.TryAddScoped<IOutboxDispatcher, OutboxDispatcher<TContext>>();
        services.TryAddScoped<IOutboxRedrive, EfOutboxRedrive<TContext>>();
        services.AddHostedService<OutboxDispatcherBackgroundService<TContext>>();
        return services;
    }
}
