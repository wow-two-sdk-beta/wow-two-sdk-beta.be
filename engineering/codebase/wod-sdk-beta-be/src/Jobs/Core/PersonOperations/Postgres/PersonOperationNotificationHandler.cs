using System.Text.Json;
using WoD.Sdk.Beta.Be.Data.Notifications;

namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Applies the signals other replicas relayed to this host's tracker.</summary>
/// <remarks>
///   - skips the notification this process sent itself, which the tracker already applied
///   - a signal sent while the connection was down is lost; there is nothing to reload on a resubscription
///   - a payload that is not a signal throws, so the listener logs it and goes on
/// </remarks>
internal sealed class PersonOperationNotificationHandler(
    PostgresPersonOperationRelayOptions options,
    PersonOperationRelayOrigin origin,
    IPersonOperationTracker tracker) : IPostgresNotificationHandler
{
    /// <inheritdoc />
    public string Channel { get; } = options.Channel;

    /// <inheritdoc />
    public ValueTask OnSubscribedAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <inheritdoc />
    public ValueTask HandleAsync(string payload, CancellationToken cancellationToken)
    {
        var envelope = JsonSerializer.Deserialize(payload, PersonOperationRelayJsonContext.Default.PersonOperationRelayEnvelope)
            ?? throw new JsonException("The payload is not a person-operation signal.");
        if (envelope.Origin != origin.Id)
        {
            tracker.ApplyRelayed(envelope.Signal);
        }

        return ValueTask.CompletedTask;
    }
}
