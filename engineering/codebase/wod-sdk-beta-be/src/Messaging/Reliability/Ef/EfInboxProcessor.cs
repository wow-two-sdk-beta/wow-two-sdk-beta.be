using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using WoD.Sdk.Beta.Be.Data.Abstractions;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>
/// EF-backed <see cref="IInboxProcessor"/> — runs the handler in the same transaction as the <c>inbox_messages</c>
/// insert, so the dedupe mark and the handler's effect commit atomically. A PK conflict on the inbox
/// row means the message was already processed.
/// </summary>
/// <typeparam name="TContext">The application's DbContext (shared with the handler's repositories via the message scope).</typeparam>
internal sealed class EfInboxProcessor<TContext>(TContext context, TimeProvider timeProvider) : IInboxProcessor
    where TContext : DbContext
{
    public async ValueTask<bool> ProcessOnceAsync(string messageId, Func<CancellationToken, ValueTask> handler, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(handler);

        // A retrying execution strategy forbids a transaction opened outside its unit, so the whole unit runs inside it. A transient
        // database fault replays the unit — the handler can run again, as it can after any broker redelivery — and a replay that finds the
        // inbox row committed (an unknown commit outcome) answers duplicate.
        var strategy = context.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await strategy.ExecuteAsync(
            async attemptToken =>
            {
                if (++attempt > 1)
                    context.ChangeTracker.Clear(); // a replay starts from what the database holds

                return await ProcessUnitAsync(messageId, handler, attemptToken);
            },
            cancellationToken);
    }

    private async Task<bool> ProcessUnitAsync(string messageId, Func<CancellationToken, ValueTask> handler, CancellationToken cancellationToken)
    {
        // Fast path: already committed by a prior delivery.
        if (await context.Set<InboxMessageEntity>().AsNoTracking().AnyAsync(entity => entity.MessageId == messageId, cancellationToken))
            return false;

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var inboxRow = new InboxMessageEntity { MessageId = messageId, SeenAtUtc = timeProvider.GetUtcNow() };
        context.Set<InboxMessageEntity>().Add(inboxRow);
        try
        {
            // Flush the inbox row first so a PK conflict here (a concurrent duplicate) is distinguishable from a handler error.
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            context.Entry(inboxRow).State = EntityState.Detached;
            if (await context.Set<InboxMessageEntity>().AsNoTracking()
                    .AnyAsync(entity => entity.MessageId == messageId, cancellationToken))
                return false;

            throw;
        }

        await handler(cancellationToken);                        // the handler's writes enlist in this transaction
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);        // inbox row + effect commit together; a handler throw rolls both back → retry
        return true;
    }
}
