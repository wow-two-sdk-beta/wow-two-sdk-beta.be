namespace WoD.Sdk.Beta.Be.Data.Notifications;

/// <summary>Holds options for the one PostgreSQL notification connection each host keeps.</summary>
public sealed record PostgresNotificationOptions
{
    /// <summary>Gets or sets the connection string of the database every host shares; empty takes the <c>AddPostgresPersistence</c> database.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Gets or sets the wait before reconnecting a lost listener. Defaults to five seconds.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);
}
