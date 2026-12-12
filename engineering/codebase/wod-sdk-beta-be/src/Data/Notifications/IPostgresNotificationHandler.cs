namespace WoD.Sdk.Beta.Be.Data.Notifications;

/// <summary>Receives the notifications of one PostgreSQL channel on every host.</summary>
public interface IPostgresNotificationHandler
{
    /// <summary>Gets the channel this handler listens on.</summary>
    string Channel { get; }

    /// <summary>Runs after every (re)subscription, before any payload; notifications sent while disconnected are lost.</summary>
    /// <param name="cancellationToken">Cancels the work when the host stops.</param>
    ValueTask OnSubscribedAsync(CancellationToken cancellationToken);

    /// <summary>Handles one payload of <see cref="Channel"/>.</summary>
    /// <param name="payload">The payload the sender committed.</param>
    /// <param name="cancellationToken">Cancels the work when the host stops.</param>
    ValueTask HandleAsync(string payload, CancellationToken cancellationToken);
}
