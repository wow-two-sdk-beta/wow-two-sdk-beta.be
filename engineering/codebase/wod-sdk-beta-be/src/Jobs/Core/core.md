# Periodic jobs

> In-process work the host runs on an interval — samplers, followers, sweeps, retention loops. One registration
> replaces a hand-written `BackgroundService` loop.

```csharp
builder.Services.AddScoped<VitalsSampling>();
builder.Services.AddPeriodicJob<VitalsSampling>(
    "vitals",
    (sampling, ct) => sampling.SampleOnceAsync(ct),
    (options, services) =>
    {
        // Read before each pass, so a test host's or local run's override and a configuration reload still count.
        var minutes = services.GetRequiredService<IConfiguration>().GetValue("Operations:VitalsSampleMinutes", 5);
        options.Interval = TimeSpan.FromMinutes(minutes);   // zero or less: the job is off until a reload turns it on
        options.PassTimeout = TimeSpan.FromMinutes(2);      // a hung pass is cancelled, the loop goes on
        options.LogExceptionDetails = false;                // log the exception type only
        options.RunWhen = sp => sp.GetRequiredService<IFeatureGate>().IsOn("vitals");   // false: the pass is skipped
        options.SingleRunner = true;                        // one host runs it; needs AddPostgresSingleRunnerLease()
    });

// No service type: the pass gets its scope's services.
builder.Services.AddPeriodicJob("follow", (services, ct) => services.GetRequiredService<IGateway>().FollowAsync(ct),
    (options, _) => options.Interval = TimeSpan.FromSeconds(10));
```

- Each pass resolves its work from a fresh DI scope, so scoped services, `DbContext`s and the actor context start clean.
- The first pass runs at start, or after `InitialDelay`; `Cadence` picks `FixedDelay` (default) or `FixedRate`.
- A failed pass is logged and counted. `LogExceptionDetails = false` logs the type only.
- Failed or timed-out passes in a row back the job off: above `Interval`, each one doubles the wait up to
  `MaxFailureBackoff` (default `null`: the lesser of 8 × `Interval` and one hour, so a job at one hour or more gets no
  backoff; `TimeSpan.Zero` keeps the cadence, and an explicit value wins). The wait is logged as event 8107, and one
  success restores the cadence. A skipped pass changes nothing.
- `RunWhen` is read at each pass from the pass scope's services; false skips the pass and counts it `skipped`. Use it
  for a switch that can flip while the host runs, such as a feature flag or an enabled setting.
- `PassTimeout` cancels a pass that runs too long; it counts as `timed_out`, not as a failure of the loop.
- Shutdown cancels the pass in flight and ends the loop quietly. A non-shutdown cancellation is a failed pass.
- Options are named after the job and read before each pass and again while the loop waits. Each job also watches the
  host `IConfiguration`: a reload re-runs its `configure` callback and applies at once, to the wait under way too, and a
  job at zero or less turns on when a reload gives it an interval. A reload whose options fail validation is logged
  (event 8110) and the last valid options stay; `IConfigurationRoot.Reload()` itself throws `AggregateException` to its
  caller on such a value, because the options monitor's refresh throws, while the job logs 8110 and keeps the last valid
  options. `InitialDelay` is read once, at host start. A duplicate job name fails at composition.
- Delays use the registered `TimeProvider`, so tests drive passes with `FakeTimeProvider`.
- Metrics (`WoD.Sdk.Beta.Be.Jobs.Core`): `periodic_job.passes` and `periodic_job.duration`, tagged `job` and
  `outcome` (`succeeded`, `failed`, `timed_out`, `skipped`, `standby`, `canceled`).
- `options.UseConfiguredInterval(configuration, key, fallback, unit, min, max)` reads a whole number of units from
  configuration, clamps it and turns the job off at zero or less.
- A job whose pass starts a costly read — a child process, a remote call — asks a `WakeableSchedule` first: the read
  runs at once after `Wake()`, when the last read named its next look while work is open, else once per idle interval.
  `Settle` records a read, `Missed` a failed one; a wake during a read keeps the next pass due.
- A long operation run for a person reacts to their sign-out or lost access through
  [person operations](./PersonOperations/person-operations.md).
- Every replica runs every job. `options.SingleRunner = true` makes only the host holding the job's lease run its
  passes (the others count `standby`) and needs an `ISingleRunnerLease`, such as `AddPostgresSingleRunnerLease()`
  ([leases](./Leases/leases.md)). A job that asks for a single runner without a registered lease fails each pass.
  Work that needs retries or persistence belongs in [Hangfire](../Hangfire/Hangfire.md); queued items belong in
  [batch pipelines](../Batches/batches.md).
