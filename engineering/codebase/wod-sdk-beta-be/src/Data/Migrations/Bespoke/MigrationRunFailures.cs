using System.Data.Common;

namespace WoD.Sdk.Beta.Be.Data.Migrations.Bespoke;

/// <summary>Names the exceptions a run reports as a failure instead of letting them propagate.</summary>
internal static class MigrationRunFailures
{
    /// <summary>Tells a failed script, connection or configuration from a cancellation or a bug, which propagate.</summary>
    /// <param name="exception">The exception a run threw.</param>
    public static bool IsRunFailure(Exception exception) =>
        exception is DbException or InvalidOperationException or NotSupportedException or IOException or TimeoutException;
}
