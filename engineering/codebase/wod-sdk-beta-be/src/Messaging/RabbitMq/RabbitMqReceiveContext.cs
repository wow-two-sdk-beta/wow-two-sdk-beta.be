using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using WoD.Sdk.Beta.Be.Messaging.Models;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.RabbitMq;

/// <summary>RabbitMQ <see cref="ReceiveContext"/> — acknowledge via the delivering channel; dead-letter publishes to the DLX with death headers, then acks.</summary>
internal sealed class RabbitMqReceiveContext(
    EventEnvelopeModel envelope,
    IChannel channel,
    BasicDeliverEventArgs delivery,
    string deadLetterExchange,
    string deadLetterRoutingKey) : ReceiveContext
{
    public override EventEnvelopeModel Envelope => envelope;

    public override ValueTask AcknowledgeAsync(CancellationToken cancellationToken)
        => channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken);

    public override ValueTask DeadLetterAsync(string reason, Exception? exception, CancellationToken cancellationToken)
        => RabbitMqDeadLetterPublisher.DeadLetterAsync(channel, delivery, deadLetterExchange, deadLetterRoutingKey, reason, exception, cancellationToken);
}
