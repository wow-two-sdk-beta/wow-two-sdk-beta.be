using Microsoft.Extensions.Logging;

namespace WoD.Sdk.Beta.Be.Jobs.Core.Leases;

/// <summary>Extends the single-runner lease with its log messages.</summary>
internal static partial class SingleRunnerLeaseLogExtensions
{
    [LoggerMessage(EventId = 8109, Level = LogLevel.Warning, Message = "The single-runner lease connection was lost; {Held} held leases are forgotten and taken again on the next hold")]
    public static partial void LeaseConnectionLost(this ILogger logger, int held);
}
