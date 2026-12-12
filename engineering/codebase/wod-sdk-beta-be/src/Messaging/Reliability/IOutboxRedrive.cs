namespace WoD.Sdk.Beta.Be.Messaging.Reliability;

/// <summary>Defines behavior that sends parked outbox rows again — rows the dispatcher stopped at the attempt cap or as poison, which stay in the table with their error.</summary>
public interface IOutboxRedrive
{
    /// <summary>Make parked rows pending again: their attempts, error and next-attempt time are reset, so the dispatcher picks them up on its next pass.</summary>
    /// <param name="messageId">The one row to redrive, or <see langword="null"/> for every parked row.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of rows redriven.</returns>
    ValueTask<int> RedriveAsync(Guid? messageId = null, CancellationToken cancellationToken = default);
}
