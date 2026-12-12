namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>Holds options for the EF inbox: how long dedupe marks are kept and how the pruning job removes older ones.</summary>
public sealed record EfInboxOptions
{
    /// <summary>How long an inbox row is kept; keep it longer than the broker's redelivery horizon. Default 14 days.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(14);

    /// <summary>Rows deleted per statement, so one pass never holds a long lock. Default 1000.</summary>
    public int PruneBatchSize { get; set; } = 1000;

    /// <summary>How often the pruning job runs (the periodic job's interval). Default 1 hour.</summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromHours(1);
}
