# Messaging.Reliability.Ef

EF-backed **transactional outbox** — stage an event in the same DB transaction as the business write, so the two
commit atomically (no dual-write, no distributed transaction). A dispatcher (NEXT) drains pending rows to the `IEventBus`.

> No `IHasDomainEvents` / entity-event-scanning: events are staged **explicitly** via `IOutbox.EnqueueAsync`. Plain
> events, no marker on aggregates.

## Wire-up

```csharp
// 1. map the outbox + inbox entities (bespoke migrator owns the DDL; EF just maps over it)
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.ApplyOutboxModel();          // → outbox_messages
    modelBuilder.ApplyInboxModel();           // → inbox_messages
}

// 2. register
builder.Services.AddEfOutbox<AppDbContext>();               // IOutbox (staging)
builder.Services.AddEfOutboxDispatcher<AppDbContext>(o => o.PollInterval = TimeSpan.FromSeconds(5));
                                                            // the claim is FOR UPDATE SKIP LOCKED on Postgres by default — see Multi-instance dispatch below
builder.Services.AddEfInbox<AppDbContext>(o => o.Retention = TimeSpan.FromDays(14));  // atomic inbox dedupe + effect + age pruning

// 3. stage inside a command (commits atomically with the entity write)
await _outbox.EnqueueAsync(
    new OutboxRecord(Guid.NewGuid().ToString(), typeof(OrderPlaced).FullName!, payloadBytes, now, headers), ct);
await _db.SaveChangesAsync(ct);               // order row + outbox row commit together
// → OutboxDispatcher polls, resolves `type` via IMessageTypeMapper, deserializes `payload` via IMessageSerializer,
//   publishes to IEventBus, stamps processed_on_utc.
```

Staging records the registered serializer's content type on the row (`content_type`), the same way a transport stamps it
on the wire envelope; dispatch fails a row loudly if that format no longer matches the registered `IMessageSerializer`
rather than deserializing it to garbage. `type` is whatever token the caller passes — `typeof(T).FullName!` above.
Resolution goes through `IMessageTypeMapper`, so a registered stable token or alias resolves; an unresolvable one costs an attempt and backs
off like a failed publish, so a replica of an older version leaves a newer replica's row for it; the row is **parked** only at the attempt
limit (error retained, see Retry, backoff and redrive) instead of being dropped.

## Headers on dispatch (`headers_json`)

The record's `Headers` are staged to `headers_json` and rebuilt into `PublishOptions` at dispatch — the outbox hop is
header-transparent. Reserved (`wod-`) control headers are **lifted onto their typed field** rather than passed through
raw, because every adapter drops caller-supplied reserved keys when writing wire headers and re-stamps its own from the
envelope:

| Staged header | Dispatched as |
|---|---|
| `wod-message-id` | `PublishOptions.MessageId` — else the row `id`, so a redelivery after a crash reuses the id the consumer's inbox dedupes on |
| `wod-reply-to` | `PublishOptions.ReplyTo` |
| `wod-conversation-id` | `PublishOptions.ConversationId` |
| `wod-partition-key` | `PublishOptions.PartitionKey` |
| `wod-event-type` · `wod-content-type` · `wod-dl-*` | dropped — the row's `type` / `content_type` columns own the first two, death headers describe a past dead-letter |
| everything else (`traceparent`, `tracestate`, app metadata) | `PublishOptions.Headers`, verbatim |

**W3C trace context survives the hop.** The bus stamps `traceparent` from the ambient `Activity`, which inside the
dispatcher's background loop is the dispatcher's — not the producer's. So dispatch first starts an `outbox dispatch`
activity parented to the row's staged `traceparent`/`tracestate`, and the publish it wraps lands in the producer's trace
instead of starting an orphan one. With no `ActivitySource` listener the staged header simply passes through untouched
and carries the trace by itself.

A caller id that is not a `Guid` cannot be the row's `Guid` primary key; staging carries it through `wod-message-id` so
it is not lost to the generated one. Malformed `headers_json` parks the row loudly (error retained, `Attempts` bumped)
rather than dispatching it without its headers.

## Migration (author for the bespoke migrator — `Migrations/NNN-add-outbox/`)

`Apply.sql`:

```sql
CREATE TABLE outbox_messages (
    id               uuid         NOT NULL,
    type             varchar(500) NOT NULL,
    payload          bytea        NOT NULL,
    content_type     varchar(100) NOT NULL DEFAULT 'application/json',
    occurred_on_utc  timestamptz  NOT NULL,
    headers_json     text         NOT NULL DEFAULT '{}',
    processed_on_utc timestamptz  NULL,
    attempts         int          NOT NULL DEFAULT 0,
    next_attempt_on_utc timestamptz NULL,          -- backoff: when a failed row is next due; NULL = due now
    error            text         NULL,
    CONSTRAINT pk_outbox_messages PRIMARY KEY (id)
);
CREATE INDEX ix_outbox_messages_pending ON outbox_messages (occurred_on_utc) WHERE processed_on_utc IS NULL;

CREATE TABLE inbox_messages (                      -- IInboxProcessor atomic dedupe + effect
    message_id  varchar(200) NOT NULL,
    seen_at_utc timestamptz  NOT NULL DEFAULT now(),
    CONSTRAINT pk_inbox_messages PRIMARY KEY (message_id)
);
CREATE INDEX ix_inbox_messages_seen_at ON inbox_messages (seen_at_utc);   -- the retention pruning scans by age
```

`Rollback.sql`:

```sql
DROP TABLE IF EXISTS inbox_messages;
DROP TABLE IF EXISTS outbox_messages;
```

### Already have an `outbox_messages` table? Add `content_type`

`content_type` is newer than the original DDL above. Existing deployments need a follow-up migration — every pre-existing
row was staged by the System.Text.Json serializer, so backfill it as such:

```sql
ALTER TABLE outbox_messages ADD COLUMN content_type varchar(100) NOT NULL DEFAULT 'application/json';
```

Without it the dispatcher's `SELECT *` claim (and the EF materializer) fails on the missing column. Leaving the column
empty rather than backfilling is also valid — dispatch then skips the format check for those rows.

### Already have the tables? Add `next_attempt_on_utc` and the inbox age index

`next_attempt_on_utc` carries the dispatcher's per-row backoff and is newer than the DDL above. Existing deployments need a follow-up
migration (`NULL` means due now, so existing pending rows are unaffected); the index serves the inbox pruning job:

```sql
ALTER TABLE outbox_messages ADD COLUMN next_attempt_on_utc timestamptz NULL;
CREATE INDEX ix_inbox_messages_seen_at ON inbox_messages (seen_at_utc);
```

Without the column the claim and the EF materializer fail on it, and so does staging: the EF materializer and the insert both name every mapped column, so `IOutbox` fails inside the application's own write transaction (the business change is rolled back with it), not only the dispatcher's claim. Add the column before deploying a version that maps it. Rollback: `DROP INDEX ix_inbox_messages_seen_at; ALTER TABLE outbox_messages DROP COLUMN next_attempt_on_utc;`.

## Types

| Type | Role |
|---|---|
| `OutboxMessageEntity` · `ApplyOutboxModel()` | maps `outbox_messages` |
| `EfOutbox<TContext>` · `AddEfOutbox<TContext>()` | `IOutbox` — adds the row to `TContext` (atomic staging) |
| `OutboxDispatcher<TContext>` · `AddEfOutboxDispatcher<TContext>(…)` | claims a batch (`IOutboxClaimRepository`) → resolves `type` (`IMessageTypeMapper`) → deserializes `payload` (`IMessageSerializer`) → rebuilds `PublishOptions` from `headers_json` (`OutboxDispatchHeaders`) → typed-publish to `IEventBus` → stamps `processed_on_utc`; polling hosted service |
| `IOutboxClaimRepository` · `IOutboxClaim` · `UnlockedOutboxClaimRepository` · `PostgresSkipLockedOutboxClaimRepository` | due-row claim seam — returns a claim handle (rows + the lock); the default picks `FOR UPDATE SKIP LOCKED` on Npgsql and an unlocked poll elsewhere |
| `InboxMessageEntity` · `ApplyInboxModel()` · `EfInboxProcessor<TContext>` · `AddEfInbox<TContext>()` · `EfInboxOptions` · `IInboxPruner` | `IInboxProcessor` — inbox row + handler effect in one transaction (inside the context's execution strategy); transport delivery remains at-least-once; a periodic job prunes rows past the retention |
| `IOutboxRedrive` | sends parked outbox rows again |

## Multi-instance dispatch (scale-out)

`AddEfOutboxDispatcher<TContext>()` registers a claim that follows the context's provider: **Postgres claims with `SELECT … FOR UPDATE SKIP LOCKED`**, any other provider polls oldest-first without locking (single-instance safe). Register your own `IOutboxClaimRepository` (or `UnlockedOutboxClaimRepository`) to choose differently.

The locking claim reads the schema, table and column names from the context's EF model (`GetSchema`, `GetTableName`, `GetColumnName`), so any naming convention or schema works — no literal `outbox_messages`. It selects only **due** rows (`processed_on_utc IS NULL AND (next_attempt_on_utc IS NULL OR next_attempt_on_utc <= now)`), oldest first, and holds the row locks in a transaction until the dispatcher saves its row changes and commits the returned `IOutboxClaim`. Concurrent dispatchers skip each other's locked rows, so every pending row is claimed by exactly one instance. The claim opens a transaction, so the dispatcher runs claim, publish and save as one unit inside `Database.CreateExecutionStrategy()`: it works with the SDK's `UseNpgsqlConventional` (retry on failure). A retried unit can publish a row again; the row id is the message id, so the consumer's inbox dedupes it. Covered by `Messaging.Tests/OutboxDispatcherTests.cs` and `OutboxSkipLockedTests.cs`.

Successfully processed rows are pruned after the retention window. Parked rows (below) retain their error and are not pruned, preserving operator evidence.

## Retry, backoff and redrive

- **Transport failure** — a publish that throws bumps the row's `attempts`, records the error and sets `next_attempt_on_utc` = now + `min(RetryMaxDelay, RetryBaseDelay × 2^(attempts−1))` × a jitter in [0.5, 1) (defaults 5 s base, 15 min cap). The batch **stops** at that row: the rest keep their attempts and are claimed on the next pass, so a broker outage spends one attempt per backoff window rather than one per poll.
- **Unknown type** — a `type` token this replica does not resolve may be an event of a newer version, so during a rolling deploy it is treated as a failed attempt: `attempts` is counted, `next_attempt_on_utc` is set with the same backoff, and a warning names the type (log 6202). The batch **goes on** (the next row may resolve). A replica that knows the type publishes the row once it is due; the row is parked only when `attempts` reaches `MaxDispatchAttempts` **and** the row is older than `MinAgeBeforePark` (default 24 h from `occurred_on_utc`), so the rolling-deploy window is a day by default; raise `MinAgeBeforePark` for a slower rollout.
- **Poison** — a content type that does not match the serializer, an undecodable payload or malformed `headers_json` can never succeed on any replica; the row is parked at once.
- **Park budget** — a failing row (publish fault or unknown type) is parked only when **both** `attempts >= MaxDispatchAttempts` **and** the row is older than `OutboxDispatcherOptions.MinAgeBeforePark` (default 24 h, measured from the row's `occurred_on_utc`). Until then it keeps retrying at the capped backoff (`RetryMaxDelay`, 15 min by default), so a continuous broker outage shorter than a day parks nothing; with the old attempts-only rule the defaults parked a row after about 18-36 minutes. Set it to `TimeSpan.Zero` to park on attempts alone.
- **Parked** — a row stopped at the park budget or as poison has `processed_on_utc` stamped and its `error` kept. It is never claimed again until redriven.
- **Redrive** — `IOutboxRedrive.RedriveAsync(messageId?, ct)` resets `processed_on_utc`, `attempts`, `error` and `next_attempt_on_utc` of one parked row (or every parked row when `messageId` is `null`) so the dispatcher sends them again. It is a deliberate operator call; nothing unparks automatically. Fix the cause first (register the type, restore the serializer).
- **Shutdown** — when the host stops mid-batch the dispatcher stops between rows, then saves the stamps of the rows already published and commits the claim on a token that shutdown does not cancel, bounded by `SettleTimeout` (10 s), so a graceful stop does not republish them.

## Inbox retention

`AddEfInbox<TContext>(o => …)` also registers a periodic job (`ef-inbox-prune:{TContext}`, the SDK's `AddPeriodicJob` primitive) that deletes `inbox_messages` rows whose `seen_at_utc` is older than `EfInboxOptions.Retention` (default 14 days — keep it longer than the broker's redelivery horizon), `PruneBatchSize` (1000) rows per statement, every `PruneInterval` (1 hour). `IInboxPruner.PruneAsync` runs one pass on demand. `EfInboxProcessor` runs its transaction inside the context's execution strategy, so it works under `UseNpgsqlConventional`; a transient database fault replays the unit, so a handler can run again, as it can after any broker redelivery. Calling `AddEfInbox<TContext>` again for the same context type changes nothing (the first call's options win); a second, different context whose type has the same `Name` throws on the duplicate job name, since one host has one `IInboxProcessor`.

## See also

- Ports: [`../IOutbox.cs`](../IOutbox.cs) · [`../OutboxRecord.cs`](../OutboxRecord.cs) · [`../IOutboxDispatcher.cs`](../IOutboxDispatcher.cs)
- Pluggable EF interceptors: `Data/EntityFrameworkCore/Interceptors/` (`AddEfSaveChangesInterceptor<T>()`)
