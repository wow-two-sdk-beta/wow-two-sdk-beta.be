namespace WoD.Sdk.Beta.Be.Data.Notifications;

/// <summary>Holds the fixed limits and names of PostgreSQL notifications.</summary>
public static class PostgresNotificationConstants
{
    /// <summary>The largest payload PostgreSQL delivers, in bytes.</summary>
    public const int MaxPayloadBytes = 7999;

    /// <summary>The application name the listener connection reports, when none is configured.</summary>
    public const string ListenerApplicationName = "wod-notifications";
}
