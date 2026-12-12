# Person operations

> A long operation accepted for a person declares how it reacts when their session ends or they lose access. The work
> runs as the service with the person recorded, and never stores their token.

```csharp
builder.Services.AddPersonOperations();              // PersonOperationOptions.SignalMemory: 1 hour
builder.Services.AddPostgresPersonOperationRelay();  // replicas only: a signal heard here reaches every replica

using var lease = tracker.Begin(new PersonOperationDeclaration
{
    Name = "report-export",
    Subject = job.Subject,
    OrganizationId = job.OrganizationId,
}, cancellationToken);

try
{
    await exporter.RunAsync(job, lease.CancellationToken);
}
catch (OperationCanceledException) when (lease.CancelReason is not null)
{
    await jobs.MarkCancelledAsync(job.Id, lease.CancelReason, cancellationToken);   // session_ended | access_lost
}
```

## Reactions

| Declared | `SessionEndedAsync(sessionId, subject)` | `AccessLostAsync(subject, organizationId)` |
|---|---|---|
| neither (background work) | continues | cancels on `Subject`, and `OrganizationId` when set |
| `SessionId` (live work, one sign-in) | cancels on `SessionId` | same |
| `OnSessionEnded = Cancel`, no `SessionId` | cancels on `Subject` | same |
| `SessionId`, `OnSessionEnded = Continue` | continues | same |
| `OnAccessLost = Continue` | per the rows above | continues |

- A signal returns how many operations it cancelled on this host, not counting one already cancelled or disposed.
- `CancelReason` is set before the token cancels, and stays null when the caller's own token cancelled first.
- A blank `SessionId` or `OrganizationId` counts as none, so a missing claim matches on the subject.
- Token callbacks run on the signal's thread (a relayed signal's, on the notification listener), so keep them short; one that throws is logged and the signal goes on.

## Signal memory

- Work that starts later than it was asked for, such as a queued job, names `AcceptedAt`: for `SignalMemory`, `Begin` returns
  a lease already cancelled when a matching signal was heard since then.
- With no `AcceptedAt`, only a signal heard while the work runs reaches it, so signing in again or regaining access is never
  held against new work. Zero turns the memory off.
- Each signal sweeps the expired entries, and a repeated signal refreshes its own, so memory holds one window's signals.

## Scope

- One tracker per host. A signal applies here first, then `IPersonOperationSignalRelay` carries it to the other replicas,
  which apply it with `ApplyRelayed`: remembered like a local one and never relayed again. The count a signal returns is
  this host's only.
- Without a relay (`AddPersonOperations` alone), a `SessionEndedAsync` or `AccessLostAsync` heard on one replica never
  cancels the same person's operation on another. A host that runs replicas calls `AddPostgresPersonOperationRelay()` on
  every one of them, beside `AddPersonOperations()` in either order.
- `AddPostgresPersonOperationRelay(configure)` sends each signal as one notification (`wod_person_operations` by default,
  set `Channel` the same on every replica) through the host's [notification connection](../../../Data/Notifications/notifications.md)
  and ignores the notification it sent itself. The database is the `AddPostgresPersistence` one unless
  `AddPostgresNotifications(configure)` sets a connection string; every replica must share it.
- A signal sent while a replica's notification connection is down is lost to that replica; nothing replays it. The signal
  memory covers operations that begin later on the replicas that heard it.
- A relay failure reaches the caller after the local cancel, so an at-least-once sender (a signal endpoint that answers an
  error) retries; a repeat cancels nothing new and relays again.
- Core does not know Identity's events; Identity bridges them to `SessionEndedAsync` and `AccessLostAsync`.
- The tracker is not durable: a restart forgets running leases and remembered signals, so re-check a resumed job's person.
