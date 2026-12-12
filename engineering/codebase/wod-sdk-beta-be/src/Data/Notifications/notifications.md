# PostgreSQL notifications

> One LISTEN connection per host, with handlers per channel, and a sender for the same database.

```csharp
// A handler: one channel, one callback per payload.
public sealed class ReportReadyHandler : IPostgresNotificationHandler
{
    public string Channel => "report_ready";
    public ValueTask OnSubscribedAsync(CancellationToken ct) => ValueTask.CompletedTask;   // reload what a missed payload would have changed
    public ValueTask HandleAsync(string payload, CancellationToken ct) => RefreshAsync(payload, ct);
}

builder.Services.AddPostgresNotificationHandler<ReportReadyHandler>();   // calls AddPostgresNotifications; listens on the AddPostgresPersistence database

// Any host, outside any transaction: every listening host receives it at once.
await sender.SendAsync("report_ready", reportId, ct);   // IPostgresNotificationSender
```

- Every host keeps one connection (`wod-notifications` application name unless the connection string sets one); it `LISTEN`s on each distinct handler channel.
- `OnSubscribedAsync` runs on every handler after each (re)subscription and before any payload: notifications sent while disconnected are lost, so refresh or evict there.
- Each payload goes to every handler of its channel, each in its own `try/catch`: a failing handler, one that throws its own `OperationCanceledException` included, is logged (9024) and the others, and the next payload, still run; only the host's shutdown stops the loop. A channel with no handler is ignored.
- A notification that arrives while the `LISTEN` commands run is handled right after the subscription callbacks, before the first wait.
- A lost connection or a failing `OnSubscribedAsync` is logged (9022) and retried after `ReconnectDelay` (five seconds by default); it never stops the host. Without any handler the listener never connects.
- `IPostgresNotificationSender` sends `SELECT pg_notify(@channel, @payload)` on its own pooled connection, so it is delivered immediately; to deliver only when a write commits, queue it on the writer's own transaction (`PublishCacheKeyInvalidationAsync` does for cache keys).
- A payload stays within `PostgresNotificationConstants.MaxPayloadBytes` (7,999 UTF-8 bytes); a larger one throws `ArgumentException`. Send an id and read the rest.
- `AddPostgresNotifications(configure)` registers once and applies every `configure`; set `ConnectionString` and `ReconnectDelay` there. PostgreSQL only.
- Events: 9021 listening (Information), 9022 lost, reconnecting (Warning), 9024 a handler failed a payload (Error).
