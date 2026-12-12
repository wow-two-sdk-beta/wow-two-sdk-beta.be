using System.Security.Cryptography;
using System.Text;

namespace WoD.Sdk.Beta.Be.Messaging.Transport;

/// <summary>
/// Builds the message id for a delivery whose producer stamped none, from the broker's own coordinates, so a
/// redelivery of the same record keeps its id and the inbox can dedupe it. A random id per delivery defeats the inbox.
/// </summary>
internal static class FallbackMessageId
{
    /// <summary>The id of a Kafka record: topic, partition and offset identify it for good.</summary>
    public static string Kafka(string topic, int partition, long offset) => $"kafka:{topic}:{partition}:{offset}";

    /// <summary>The id of a JetStream message: its stream and the stream sequence the server assigned.</summary>
    public static string Nats(string stream, ulong streamSequence) => $"nats:{stream}:{streamSequence}";

    /// <summary>
    /// The id of a JetStream message whose delivery carries no stream metadata, which a consumer delivery always does: a hash of its
    /// subject and body, so even then a redelivery keeps its id. Identical id-less messages on one subject collapse into one.
    /// </summary>
    public static string NatsUnsequenced(string subject, ReadOnlySpan<byte> body) => Hash("nats", subject, body);

    /// <summary>
    /// The id of a Service Bus message with no <c>MessageId</c>: the entity path and the broker-assigned sequence number. Sequence
    /// numbers are unique per entity only, so the path (queue, or <c>topic/Subscriptions/subscription</c>) keeps two entities apart.
    /// </summary>
    public static string ServiceBus(string entityPath, long sequenceNumber) => $"servicebus:{entityPath}:{sequenceNumber}";

    /// <summary>
    /// The id of a RabbitMQ message, which carries no broker-side coordinate a redelivery keeps: a hash of what the producer
    /// sent (exchange, routing key, correlation id, timestamp, body). Identical messages without an id, correlation id or
    /// timestamp collapse into one — producers should set <c>message-id</c>.
    /// </summary>
    public static string RabbitMq(string exchange, string routingKey, string? correlationId, long timestamp, ReadOnlySpan<byte> body)
        => Hash("rabbitmq", $"{exchange}\0{routingKey}\0{correlationId}\0{timestamp}", body);

    private static string Hash(string prefix, string head, ReadOnlySpan<byte> body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(head + "\0"));
        hash.AppendData(body);
        return prefix + ":" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
