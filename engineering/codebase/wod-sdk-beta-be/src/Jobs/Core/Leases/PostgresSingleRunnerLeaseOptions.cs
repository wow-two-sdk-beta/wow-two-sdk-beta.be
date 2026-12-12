namespace WoD.Sdk.Beta.Be.Jobs.Core.Leases;

/// <summary>Holds options for the one PostgreSQL connection that holds this host's single-runner leases.</summary>
public sealed record PostgresSingleRunnerLeaseOptions
{
    /// <summary>Gets or sets the connection string of the database every host shares; empty takes the <c>AddPostgresPersistence</c> database. Connect directly, not through a transaction-pooling proxy.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets how long the liveness check of the held connection may take before the connection counts as lost. Defaults to five seconds.</summary>
    public TimeSpan AliveCheckTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
