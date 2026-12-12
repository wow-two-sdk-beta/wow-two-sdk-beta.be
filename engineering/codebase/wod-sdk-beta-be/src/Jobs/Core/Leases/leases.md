# Single-runner leases

> One host at a time runs a piece of work: a named lease that a host takes, confirms at each pass and gives up at
> shutdown. Periodic jobs use it through `SingleRunner`; any other loop can call `ISingleRunnerLease` itself.

```csharp
builder.Services.AddPostgresPersistence(/* ... */);
builder.Services.AddPostgresSingleRunnerLease();           // the database of AddPostgresPersistence, or set ConnectionString

builder.Services.AddPeriodicJob<Reports>("nightly-report", (reports, ct) => reports.BuildAsync(ct),
    options => options.SingleRunner = true);               // only the lease holder runs; the others count `standby`
```

- `ISingleRunnerLease.TryHoldAsync(name)` takes the lease, or confirms a hold, and answers true while this host holds it;
  `ReleaseAsync(name)` gives it up. A periodic job asks at each pass, so a replica takes over within one interval of the
  holder stopping.
- The PostgreSQL lease keeps one dedicated, unpooled connection per host and takes `pg_try_advisory_lock(class, key)` on it
  for each name (`class` is `SingleRunnerLeaseConstants.AdvisoryLockClass`, `key` a hash of the name). A session lock
  needs no table and no clock, and the server frees it when the holder's connection ends, so a crashed host never
  strands a lease.
- Before each hold, a live connection answers `SELECT 1` within `AliveCheckTimeout`; a connection that does not is
  dropped, every held name is forgotten (the server already freed them; event 8109) and the lease reconnects.
- At most one runner at a time, except a pass already running on a host whose connection just dropped: that pass
  finishes while another host takes over.
- Connect directly. A transaction-pooling proxy such as PgBouncer in transaction mode does not keep session locks.
- A hash collision makes two names share one holder; it never lets one name run twice.
- The job loop logs 8105 when a host starts running a job, 8106 when it goes on standby (first time, or after losing the
  hold) and 8108 when a release fails; a failed release is swallowed, since closing the connection frees the lease.
  A host's shutdown releases its leases before it stops.
- A lease is leadership, not per-pass mutual exclusion; it does not retry, persist or record a last success. Work that
  needs those belongs in [Hangfire](../../Hangfire/Hangfire.md).
