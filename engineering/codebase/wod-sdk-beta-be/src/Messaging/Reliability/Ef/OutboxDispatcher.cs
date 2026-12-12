using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using WoD.Sdk.Beta.Be.Messaging.Serialization;
using WoD.Sdk.Beta.Be.Messaging.Transport;
using WoD.Sdk.Beta.Be.Foundation.Results;
using WoD.Sdk.Beta.Be.Messaging.Serialization.Serializers;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>
/// Drains due <see cref="OutboxMessageEntity"/> rows to the event bus: claim a batch (via <see cref="IOutboxClaimRepository"/>),
/// resolve the CLR type (via <see cref="IMessageTypeMapper"/>), deserialize the payload (via <see cref="IMessageSerializer"/>),
/// publish, then stamp <c>ProcessedOnUtc</c>. A publish failure bumps <c>Attempts</c>, schedules the row's next attempt with
/// exponential backoff and stops the batch; an unknown type costs an attempt the same way but lets the batch go on, because a newer replica may
/// know it; either failure parks the row only at <see cref="OutboxDispatcherOptions.MaxDispatchAttempts"/> once it is also older than <see cref="OutboxDispatcherOptions.MinAgeBeforePark"/>; a row that can never succeed (wrong content type, undecodable payload, malformed headers) is parked at once. Parked rows keep
/// their error and wait for <see cref="IOutboxRedrive"/>.
/// </summary>
/// <typeparam name="TContext">The application's DbContext.</typeparam>
internal sealed partial class OutboxDispatcher<TContext>(
    TContext context,
    OutboxEventPublisher publisher,
    IOutboxClaimRepository claimStrategy,
    IMessageSerializer serializer,
    IMessageTypeMapper typeResolver,
    TimeProvider timeProvider,
    OutboxDispatcherOptions options,
    ILogger<OutboxDispatcher<TContext>> logger) : IOutboxDispatcher
    where TContext : DbContext
{
    public async ValueTask<int> DispatchAsync(int batchSize, CancellationToken cancellationToken)
    {
        // The claim opens its own transaction, so under a retrying execution strategy claim, publish and save run as one retryable unit.
        // A retried unit can publish a row again; the row id is the message id, so the consumer's inbox dedupes it.
        var strategy = context.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(attemptToken => DispatchBatchAsync(batchSize, attemptToken), cancellationToken);
    }

    private async Task<int> DispatchBatchAsync(int batchSize, CancellationToken cancellationToken)
    {
        var opt = options;
        context.ChangeTracker.Clear(); // a retried unit starts from what the database holds
        await using var claim = await claimStrategy.ClaimPendingAsync(context, batchSize, timeProvider.GetUtcNow(), cancellationToken);

        var dispatched = 0;
        foreach (var row in claim.Rows)
        {
            // Stop between rows on shutdown; the rows already published are settled below, so none is published twice.
            if (cancellationToken.IsCancellationRequested)
                break;

            // A token this replica cannot resolve may be a newer replica's event during a rolling deploy, so it costs an attempt like a
            // failed publish and parks only at the attempt limit; the rest of the batch goes on, since the next row may resolve.
            var eventType = string.IsNullOrEmpty(row.Type) ? null : typeResolver.ResolveType(row.Type);
            if (eventType is null)
            {
                Retry(row, $"Unresolved event type '{row.Type}'.", opt);
                LogTypeUnresolved(row.Id, row.Type, row.Attempts, opt.MaxDispatchAttempts);
                continue;
            }

            // Park a row whose content type does not match the registered serializer; empty means unchecked.
            if (!string.IsNullOrEmpty(row.ContentType) && !string.Equals(row.ContentType, serializer.ContentType, StringComparison.OrdinalIgnoreCase))
            {
                Park(row, $"Payload content type '{row.ContentType}' does not match the registered serializer '{serializer.ContentType}'.");
                LogContentTypeMismatch(row.Id, row.ContentType, serializer.ContentType);
                continue;
            }

            if (serializer.Deserialize(row.Payload, eventType).IsFailure(out var decodeError, out var @event))
            {
                Park(row, decodeError.Message);
                continue;
            }

            // Read headers_json back so the staged headers, W3C trace context above all, reach the wire; malformed JSON never parses.
            Dictionary<string, string> staged;
            try
            {
                staged = OutboxDispatchHeaderMapper.Read(row.HeadersJson);
            }
            catch (System.Text.Json.JsonException ex)
            {
                Park(row, ex.Message);
                continue;
            }

            try
            {
                // Re-root the publish in the producer's trace — the bus stamps traceparent from the ambient Activity.
                using (OutboxDispatchHeaderMapper.StartTraceContinuation(staged))
                {
                    await publisher.PublishAsync(eventType, @event, OutboxDispatchHeaderMapper.ToPublishOptions(staged, row.Id), cancellationToken);
                }

                row.ProcessedOnUtc = timeProvider.GetUtcNow();
                row.NextAttemptOnUtc = null;
                row.Error = null;
                dispatched++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // A transport fault: back this row off and leave the rest of the batch untouched — they would fail the same way.
                Retry(row, ex.Message, opt);
                LogDispatchFailed(ex, row.Id);
                break;
            }
        }

        // Settle on a token shutdown does not cancel, bounded by the settle timeout: a published row must keep its stamp.
        using var settle = new CancellationTokenSource(opt.SettleTimeout, timeProvider);
        if (claim.Rows.Count > 0)
            await context.SaveChangesAsync(settle.Token);

        await claim.CommitAsync(settle.Token);
        return dispatched;
    }

    /// <inheritdoc />
    public async ValueTask<int> PruneProcessedAsync(TimeSpan retention, CancellationToken cancellationToken)
    {
        var cutoff = timeProvider.GetUtcNow() - retention;
        return await context.Set<OutboxMessageEntity>()
            .Where(row => row.ProcessedOnUtc != null && row.Error == null && row.ProcessedOnUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }

    // Stop a row that can never succeed: stamp ProcessedOnUtc with the error, so it becomes a retained failed record for IOutboxRedrive.
    private void Park(OutboxMessageEntity row, string error)
    {
        row.Attempts++;
        row.Error = error;
        row.NextAttemptOnUtc = null;
        row.ProcessedOnUtc = timeProvider.GetUtcNow();
    }

    // Bump attempts and back the row off exponentially. The row is parked only once it is at the attempt cap AND older than
    // MinAgeBeforePark; a younger row keeps retrying at the capped backoff, so a long broker outage does not park a healthy batch.
    private void Retry(OutboxMessageEntity row, string error, OutboxDispatcherOptions opt)
    {
        if (row.Attempts + 1 >= opt.MaxDispatchAttempts && timeProvider.GetUtcNow() - row.OccurredOnUtc >= opt.MinAgeBeforePark)
        {
            Park(row, error);
            return;
        }

        row.Attempts++;
        row.Error = error;
        row.NextAttemptOnUtc = timeProvider.GetUtcNow() + OutboxBackoff.Delay(row.Attempts, opt.RetryBaseDelay, opt.RetryMaxDelay, Random.Shared.NextDouble());
    }

    [LoggerMessage(EventId = 6201, Level = LogLevel.Error, Message = "Outbox dispatch failed for message {Id}")]
    private partial void LogDispatchFailed(Exception exception, Guid id);

    [LoggerMessage(EventId = 6202, Level = LogLevel.Warning, Message = "Outbox message {Id} has event type {Type} that this replica does not know (attempt {Attempts} of {MaxAttempts}); a newer replica may publish it, and it is parked at the limit")]
    private partial void LogTypeUnresolved(Guid id, string type, int attempts, int maxAttempts);

    [LoggerMessage(EventId = 6204, Level = LogLevel.Error, Message = "Outbox message {Id} was staged as {RowContentType} but the registered serializer produces {SerializerContentType}")]
    private partial void LogContentTypeMismatch(Guid id, string rowContentType, string serializerContentType);
}
