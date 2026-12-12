using Microsoft.EntityFrameworkCore;
using WoD.Sdk.Beta.Be.Jobs.Core;
using WoD.Sdk.Beta.Be.Foundation.Options;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WoD.Sdk.Beta.Be.Data.Abstractions;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>DI registration for the EF-backed atomic inbox processor.</summary>
public static class EfInboxServiceCollectionExtensions
{
    /// <summary>
    /// Replace the default <see cref="IInboxProcessor"/> with the EF-backed atomic dedupe/effect processor over <typeparamref name="TContext"/>.
    /// The context must map <see cref="InboxMessageEntity"/> (call <c>modelBuilder.ApplyInboxModel()</c>) and the <c>inbox_messages</c>
    /// table must exist. Scoped so it shares the message's DbContext (and thus transaction) with the handler's repositories.
    /// A periodic job (<c>ef-inbox-prune:{TContext}</c>) deletes rows older than <see cref="EfInboxOptions.Retention"/>.
    /// A second call for the same <typeparamref name="TContext"/> does nothing (the first call's options win); a different context with the same type name throws, because the job names collide.
    /// </summary>
    /// <typeparam name="TContext">The application's DbContext.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional inbox options (retention, prune batch size, prune interval).</param>
    public static IServiceCollection AddEfInbox<TContext>(this IServiceCollection services, Action<EfInboxOptions>? configure = null)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IInboxPruner) && descriptor.ImplementationType == typeof(EfInboxPruner<TContext>)))
            return services; // already registered for this context type: the first call's options win
        services.AddValidatedOptions<EfInboxOptions>(
            configure,
            builder => builder
                .Validate(options => options.Retention > TimeSpan.Zero, "EfInboxOptions.Retention must be positive.")
                .Validate(options => options.PruneBatchSize > 0, "EfInboxOptions.PruneBatchSize must be positive.")
                .Validate(options => options.PruneInterval > TimeSpan.Zero, "EfInboxOptions.PruneInterval must be positive."));
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Scoped<IInboxProcessor, EfInboxProcessor<TContext>>());
        services.TryAddScoped<IInboxPruner, EfInboxPruner<TContext>>();
        services.AddPeriodicJob<IInboxPruner>(
            $"ef-inbox-prune:{typeof(TContext).Name}",
            async (pruner, cancellationToken) => await pruner.PruneAsync(cancellationToken),
            (job, provider) => job.Interval = provider.GetRequiredService<EfInboxOptions>().PruneInterval);
        return services;
    }
}
