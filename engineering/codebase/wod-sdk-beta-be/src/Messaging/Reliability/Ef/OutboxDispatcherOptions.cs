using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WoD.Sdk.Beta.Be.Messaging.Serialization;
using WoD.Sdk.Beta.Be.Messaging.Transport;
using WoD.Sdk.Beta.Be.Foundation.Results;

namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>Holds options for the outbox dispatcher hosted service.</summary>
public sealed record OutboxDispatcherOptions
{
    /// <summary>How often the dispatcher polls for pending rows. Default 5s.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Maximum rows dispatched per pass. Default 100.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>Attempts before a row that keeps failing may be stopped and retained with its error for operator inspection; it is parked only once it is also older than <see cref="MinAgeBeforePark"/>. Default 10.</summary>
    public int MaxDispatchAttempts { get; set; } = 10;

    /// <summary>How old a row (from <c>occurred_on_utc</c>) must be before a failing one at <see cref="MaxDispatchAttempts"/> is parked; until then it keeps retrying at the capped backoff, so a broker outage shorter than this never parks rows. Default 24 hours.</summary>
    public TimeSpan MinAgeBeforePark { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Delay before the second attempt of a failed row; each further attempt doubles it (with jitter) up to <see cref="RetryMaxDelay"/>. Default 5s.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest wait between two attempts of one row. Default 15 minutes.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Longest the dispatcher spends saving a batch's outcome and committing its claim when the host is stopping, so published rows keep their stamp. Default 10s.</summary>
    public TimeSpan SettleTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long successfully processed rows are retained before pruning. Failed rows are retained. Default 7 days.</summary>
    public TimeSpan RetentionPeriod { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often the dispatcher prunes old processed rows. Default 15 minutes.</summary>
    public TimeSpan PruneInterval { get; set; } = TimeSpan.FromMinutes(15);
}
