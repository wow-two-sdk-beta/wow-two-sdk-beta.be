# Context transactions

> One atomic unit of work for library code: it joins the current transaction through a savepoint, or begins its own.

```csharp
var redeemed = await db.InTransactionAsync(
    async token =>
    {
        db.Redemptions.Add(redemption);
        await db.SaveChangesAsync(token);
        return await ApplyStepsAsync(db, token);
    },
    keep: result => result.Succeeded,
    cancellationToken);
```

## When to use it

- Library code that cannot rely on the host: a host may not call `AddDataSession`, may use a non-relational provider in tests, or may already hold a transaction.
- Use `IDataSession` for the host's own request boundary; it owns the transaction, rejects an existing one and settles once per scope.
- Both compose: inside an open session unit the helper takes a savepoint, because a savepoint never replaces `CurrentTransaction`.
- It replaces the hand-rolled "join `CurrentTransaction` if one exists, else begin one, skip on non-relational" pattern.

## Behaviour

| Context state | Behaviour |
|---|---|
| ambient `TransactionScope`, relational | throws `InvalidOperationException` before anything runs, like `IDataSession` |
| no current transaction | refuses to start while the context has unsaved changes; else owns one, inside the context's execution strategy: capture, begin, work; keep: `SaveChanges` and commit; discard: roll back and detach the work, return the value; exception: roll back (a failing rollback is swallowed), detach, rethrow |
| current transaction | joins: no savepoint support throws; else `SaveChanges` flushes the caller's pending changes, then `sdk_tx_{n}`; keep: `SaveChanges` and release; discard: roll back to the savepoint, release, detach, return the value; exception: the same rollback with its failure swallowed, detach, rethrow |
| non-relational | refuses to start while the context has unsaved changes; else runs unprotected: keep: `SaveChanges`; discard or exception: detach the work (rethrow on exception) |

- `keep` reads the value: null keeps every value, a false keep rolls back and still returns the value (a failed step reported as a value).
- A unit that owns its transaction refuses to start while `ChangeTracker.HasChanges()` is true: it throws `InvalidOperationException` before `work` runs, naming `SaveChanges` and discarding. A rollback, or a retry under a retrying strategy, would otherwise detach the caller's pending entities and commit without them. The refusal comes before the execution strategy, so it never retries. The non-relational path refuses alike.
- When joining, the caller's pending changes are flushed into the outer transaction first, so they survive the savepoint rollback.
- A retrying execution strategy reruns the whole owned unit, so `work` must be repeatable. A joined unit never retries.
- Rollback detaches through a [tracker checkpoint](../Tracking/tracking.md): only the entities the work touched, so the caller's other entities stay tracked. Reload the detached ones before further writes.
- If the tracker restore itself fails, the tracker is cleared and event 3305 is logged; the original exception, or the discarded value, still reaches the caller.
- Savepoint names `sdk_tx_{n}` never collide with the session's `sdk_unit_{n}`.
- A failing rollback on the discard path propagates, after the detach has run: a failing savepoint rollback also leaves the outer transaction unusable.
