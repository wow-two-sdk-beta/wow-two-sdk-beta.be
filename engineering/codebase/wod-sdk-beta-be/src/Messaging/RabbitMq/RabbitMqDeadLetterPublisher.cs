using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.RabbitMq;

/// <summary>
/// Dead-letters a delivery by publishing it to the dead-letter exchange with the death headers (<c>wod-dl-reason</c>,
/// <c>wod-dl-exception-type</c>) and a publisher confirm, then acking the original — the same shape as the NATS and Kafka adapters.
/// A bare nack would move the message through the queue's native DLX with no reason.
/// </summary>
internal static class RabbitMqDeadLetterPublisher
{
    public static async ValueTask DeadLetterAsync(
        IChannel channel,
        BasicDeliverEventArgs delivery,
        string deadLetterExchange,
        string deadLetterRoutingKey,
        string reason,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        try
        {
            var headers = new Dictionary<string, object?>(delivery.BasicProperties.Headers ?? new Dictionary<string, object?>(), StringComparer.Ordinal)
            {
                [MessageHeaderConstants.DeadLetterReason] = reason,
            };
            if (exception is not null)
                headers[MessageHeaderConstants.DeadLetterExceptionType] = exception.GetType().FullName ?? exception.GetType().Name;

            var properties = new BasicProperties(delivery.BasicProperties) { Headers = headers };
            await channel.BasicPublishAsync(deadLetterExchange, deadLetterRoutingKey, mandatory: false, properties, delivery.Body, cancellationToken);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The publish was not confirmed: the queue's native DLX still moves the message, without the reason.
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, cancellationToken);
        }
    }
}
