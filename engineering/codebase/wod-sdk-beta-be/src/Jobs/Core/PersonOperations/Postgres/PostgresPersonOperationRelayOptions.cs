namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Holds options for relaying person-operation signals over a PostgreSQL notification channel.</summary>
/// <remarks>The connection and the reconnect delay belong to <c>PostgresNotificationOptions</c>, shared by every channel.</remarks>
public sealed record PostgresPersonOperationRelayOptions
{
    /// <summary>Gets or sets the notification channel. Every replica of one host must use the same one. Defaults to <c>wod_person_operations</c>.</summary>
    public string Channel { get; set; } = "wod_person_operations";
}
