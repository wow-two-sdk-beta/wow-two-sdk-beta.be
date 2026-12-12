using System.Text.Json;
using WoD.Sdk.Beta.Be.Data.Notifications;

namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Sends each signal as one notification on the shared database, outside any transaction.</summary>
/// <param name="options">The channel.</param>
/// <param name="origin">This process's id, which the receivers use to skip their own sends.</param>
/// <param name="sender">Sends the notification.</param>
internal sealed class PostgresPersonOperationSignalRelay(
    PostgresPersonOperationRelayOptions options,
    PersonOperationRelayOrigin origin,
    IPostgresNotificationSender sender) : IPersonOperationSignalRelay
{
    /// <inheritdoc />
    public async ValueTask SendAsync(PersonOperationSignal signal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var payload = JsonSerializer.Serialize(new PersonOperationRelayEnvelope(origin.Id, signal), PersonOperationRelayJsonContext.Default.PersonOperationRelayEnvelope);
        await sender.SendAsync(options.Channel, payload, cancellationToken).ConfigureAwait(false);
    }
}
