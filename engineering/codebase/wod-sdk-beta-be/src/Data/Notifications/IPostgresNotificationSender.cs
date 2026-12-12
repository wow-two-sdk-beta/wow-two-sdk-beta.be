namespace WoD.Sdk.Beta.Be.Data.Notifications;

/// <summary>Sends notifications outside any transaction, on the database every host listens to.</summary>
public interface IPostgresNotificationSender
{
    /// <summary>Delivers <paramref name="payload"/> to every host listening on <paramref name="channel"/> at once.</summary>
    /// <param name="channel">The channel the handlers listen on.</param>
    /// <param name="payload">The payload; at most <see cref="PostgresNotificationConstants.MaxPayloadBytes"/> UTF-8 bytes.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <exception cref="ArgumentException">The channel is blank or the payload exceeds the limit.</exception>
    Task SendAsync(string channel, string payload, CancellationToken cancellationToken = default);
}
