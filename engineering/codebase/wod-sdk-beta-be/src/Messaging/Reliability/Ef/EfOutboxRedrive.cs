using Microsoft.EntityFrameworkCore;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>EF-backed <see cref="IOutboxRedrive"/>: one set-based update over the parked rows (processed with an error).</summary>
/// <typeparam name="TContext">The application's DbContext.</typeparam>
internal sealed class EfOutboxRedrive<TContext>(TContext context) : IOutboxRedrive
    where TContext : DbContext
{
    public async ValueTask<int> RedriveAsync(Guid? messageId = null, CancellationToken cancellationToken = default)
    {
        var parked = context.Set<OutboxMessageEntity>().Where(row => row.ProcessedOnUtc != null && row.Error != null);
        if (messageId is { } id)
            parked = parked.Where(row => row.Id == id);

        return await parked.ExecuteUpdateAsync(
            set => set
                .SetProperty(row => row.ProcessedOnUtc, (DateTimeOffset?)null)
                .SetProperty(row => row.NextAttemptOnUtc, (DateTimeOffset?)null)
                .SetProperty(row => row.Attempts, 0)
                .SetProperty(row => row.Error, (string?)null),
            cancellationToken);
    }
}
