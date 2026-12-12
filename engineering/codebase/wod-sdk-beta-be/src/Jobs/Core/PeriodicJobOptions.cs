namespace WoD.Sdk.Beta.Be.Jobs.Core;

/// <summary>Holds options for one periodic job: how often a pass runs, how passes are spaced, when a pass is skipped and how a failure is logged.</summary>
/// <remarks>Named after the job and read before each pass and after any change, so configuration overrides applied after registration — a test host's, a local run's — and a configuration reload still count.</remarks>
public sealed record PeriodicJobOptions
{
    /// <summary>Gets or sets the time between passes. Zero or less turns the job off until a change turns it on. Defaults to one minute.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Gets or sets how passes are spaced. Defaults to <see cref="PeriodicJobCadence.FixedDelay"/>.</summary>
    public PeriodicJobCadence Cadence { get; set; } = PeriodicJobCadence.FixedDelay;

    /// <summary>Gets or sets how long the first pass waits after the host starts. Defaults to zero: the first pass runs at once.</summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Gets or sets the longest one pass may run before its token is cancelled; <see langword="null"/> (the default) sets no limit.</summary>
    public TimeSpan? PassTimeout { get; set; }

    /// <summary>Gets or sets whether a failed pass logs the exception itself. <see langword="false"/> logs only its type name, for work whose
    /// exceptions may carry inputs — process arguments, hosts, values. Defaults to <see langword="true"/>.</summary>
    public bool LogExceptionDetails { get; set; } = true;

    /// <summary>Gets or sets whether only the host holding the job's lease runs its passes. Needs an <see cref="Leases.ISingleRunnerLease"/>, such as <c>AddPostgresSingleRunnerLease()</c>. Defaults to <see langword="false"/>.</summary>
    public bool SingleRunner { get; set; }

    /// <summary>Gets or sets the longest wait after failed passes; above <see cref="Interval"/>, each failed or timed-out pass in a row doubles the wait up to it.
    /// <see langword="null"/> (the default) means the lesser of 8 × <see cref="Interval"/> and one hour, so a job at one hour or more gets no backoff; <see cref="TimeSpan.Zero"/> keeps the cadence.</summary>
    public TimeSpan? MaxFailureBackoff { get; set; }

    /// <summary>Gets or sets a gate read at each pass from the pass scope's services; <see langword="false"/> skips the pass. <see langword="null"/> (the default) runs every pass.</summary>
    public Func<IServiceProvider, bool>? RunWhen { get; set; }
}
