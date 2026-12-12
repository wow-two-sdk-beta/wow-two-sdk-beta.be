using Microsoft.Extensions.Logging;

namespace WoD.Sdk.Beta.Be.Jobs.Core;

/// <summary>Extends the periodic jobs domain with its log messages.</summary>
internal static partial class PeriodicJobLogExtensions
{
    [LoggerMessage(EventId = 8101, Level = LogLevel.Information, Message = "Periodic job {Job} is off: its interval is zero or less")]
    public static partial void PeriodicJobOff(this ILogger logger, string job);

    [LoggerMessage(EventId = 8102, Level = LogLevel.Error, Message = "Periodic job {Job} failed a pass; the next pass runs on schedule")]
    public static partial void PeriodicJobFailed(this ILogger logger, Exception exception, string job);

    [LoggerMessage(EventId = 8103, Level = LogLevel.Error, Message = "Periodic job {Job} failed a pass ({FailureType}); the next pass runs on schedule")]
    public static partial void PeriodicJobFailedQuietly(this ILogger logger, string job, string failureType);

    [LoggerMessage(EventId = 8104, Level = LogLevel.Warning, Message = "Periodic job {Job} ran past its {Timeout} pass timeout; the next pass runs on schedule")]
    public static partial void PeriodicJobTimedOut(this ILogger logger, string job, TimeSpan timeout);

    [LoggerMessage(EventId = 8107, Level = LogLevel.Warning, Message = "Periodic job {Job} failed {Failures} passes in a row; the next pass waits {Delay}")]
    public static partial void PeriodicJobBackingOff(this ILogger logger, string job, int failures, TimeSpan delay);

    [LoggerMessage(EventId = 8110, Level = LogLevel.Warning, Message = "Periodic job {Job} could not read its options; the last valid options stay in force")]
    public static partial void PeriodicJobOptionsUnreadable(this ILogger logger, Exception exception, string job);

    [LoggerMessage(EventId = 8105, Level = LogLevel.Information, Message = "Periodic job {Job} runs on this host now")]
    public static partial void PeriodicJobLeaseHeld(this ILogger logger, string job);

    [LoggerMessage(EventId = 8106, Level = LogLevel.Information, Message = "Periodic job {Job} is on standby; another host holds its lease")]
    public static partial void PeriodicJobOnStandby(this ILogger logger, string job);

    [LoggerMessage(EventId = 8108, Level = LogLevel.Warning, Message = "Periodic job {Job} could not release its lease; the lease frees itself when this host's connection ends")]
    public static partial void PeriodicJobLeaseReleaseFailed(this ILogger logger, Exception exception, string job);
}
