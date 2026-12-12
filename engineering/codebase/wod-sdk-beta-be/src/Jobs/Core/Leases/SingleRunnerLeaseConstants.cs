namespace WoD.Sdk.Beta.Be.Jobs.Core.Leases;

/// <summary>Holds the fixed names and keys of the single-runner lease.</summary>
public static class SingleRunnerLeaseConstants
{
    /// <summary>The first key of every lease's advisory lock: "w2jb"; the migration runner's locks use <c>0x77326D67</c>.</summary>
    public const int AdvisoryLockClass = 0x77326A62;

    /// <summary>The application name the lease connection reports, when none is configured.</summary>
    public const string ApplicationName = "wod-single-runner-lease";
}
