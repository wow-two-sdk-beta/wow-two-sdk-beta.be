namespace WoD.Sdk.Beta.Be.Jobs.Core.Leases;

/// <summary>Holds named leases so one host at a time runs a piece of work.</summary>
public interface ISingleRunnerLease
{
    /// <summary>Takes or confirms the lease.</summary>
    /// <param name="name">The lease's name.</param>
    /// <param name="cancellationToken">The token that cancels the call.</param>
    /// <returns><see langword="true"/> while this host holds the lease.</returns>
    ValueTask<bool> TryHoldAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Gives the lease up when this host holds it.</summary>
    /// <param name="name">The lease's name.</param>
    /// <param name="cancellationToken">The token that cancels the call.</param>
    ValueTask ReleaseAsync(string name, CancellationToken cancellationToken = default);
}
