using Microsoft.Extensions.Logging;

namespace WoD.Sdk.Beta.Be.Data.Sessions;

/// <summary>Extends the data-session domain with its log messages — static because the session is generic and the logging source generator emits into the declaring type.</summary>
internal static partial class DataSessionLogExtensions
{
    [LoggerMessage(EventId = 3301, Level = LogLevel.Error, Message = "Data-session transaction cleanup failed in state {State}")]
    public static partial void TransactionCleanupFailed(this ILogger logger, Exception exception, DataSessionState state);

    [LoggerMessage(EventId = 3302, Level = LogLevel.Error, Message = "Cleanup could not confirm rollback after an uncertain commit; reconcile before retrying")]
    public static partial void UncertainCommitCleanupFailed(this ILogger logger, Exception exception);

    [LoggerMessage(EventId = 3303, Level = LogLevel.Error, Message = "Data-session callback failed; completed {Completed} of {Total}, state {State}")]
    public static partial void CallbackFailed(this ILogger logger, Exception exception, int completed, int total, DataSessionState state);

    [LoggerMessage(EventId = 3304, Level = LogLevel.Error, Message = "A data session was disposed while another of its operations was running; its transaction is left to the context's disposal")]
    public static partial void DisposedWhileBusy(this ILogger logger);

    [LoggerMessage(EventId = 3305, Level = LogLevel.Error, Message = "Restoring tracked entities after a rollback failed; the tracker was cleared")]
    public static partial void TrackerRestoreFailed(this ILogger logger, Exception exception);
}
