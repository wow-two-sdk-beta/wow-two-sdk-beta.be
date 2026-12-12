# Change tracker checkpoints

> Records the tracked entities before a unit of work, so a rollback detaches only what that work touched.

```csharp
var checkpoint = ChangeTrackerCheckpoint.Capture(db);
try
{
    await SaveRiskyWorkAsync(db, ct);
}
catch
{
    await RollBackToSavepointAsync(ct);
    checkpoint.Restore();   // the entities the work never touched stay tracked
    throw;
}
```

- `Capture` runs `DetectChanges`, then stores each tracked entity's state, a snapshot of each property value and the member set of each collection navigation. Cost: one value snapshot per tracked property and one set per collection navigation per capture.
- `Restore` runs `DetectChanges` and detaches every tracked entity the work added, changed, deleted or reached. It returns the count.
- An entity is kept only when it was captured `Unchanged`, is `Unchanged` now, and every property still equals its snapshot. A saved change counts as a change: the in-memory object no longer matches the pre-work row.
- An entity whose collection lost or gained a member since the capture counts as changed, even when it removed the member only: a removed many-to-many link or a removed child leaves the owner's in-memory collection stale, so the owner is detached.
- An entity that points at a detached entity through a reference or collection navigation is detached too, repeated until stable. A parent whose collection gained an item is detached with the item, so a later `SaveChanges` inserts nothing.
- An owned entity is kept only while its owner is kept, and an owner goes with its changed owned entity.
- An entity with a complex property is always detached: its values are not snapshotted.
- Navigations are read through `NavigationEntry.CurrentValue` only; nothing is loaded.
- Detached objects are plain objects again: reload them before further writes, as after `ChangeTracker.Clear()`.
- The data session captures a checkpoint at each nested unit and restores it when that unit is abandoned. `InTransactionAsync` does the same around its own unit. See [sessions](../../Sessions/sessions.spec.md) and [transactions](../Transactions/transactions.md).
