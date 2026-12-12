using System.Globalization;
using System.Reflection;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WoD.Sdk.Beta.Be.Messaging.Serialization;
using WoD.Sdk.Beta.Be.Messaging.Transport;
using WoD.Sdk.Beta.Be.Foundation.Results;
using WoD.Sdk.Beta.Be.Messaging.Models;
using WoD.Sdk.Beta.Be.Messaging.Buses;

namespace WoD.Sdk.Beta.Be.Messaging.Kafka;

/// <summary>Holds options for the Kafka event-bus adapter.</summary>
public sealed record KafkaOptions
{
    /// <summary>Bootstrap servers (host:port[,host:port]). Default local.</summary>
    public string BootstrapServers { get; set; } = "localhost:9092";

    /// <summary>Topic events are produced to / consumed from. Default <c>wod.events</c>.</summary>
    public string Topic { get; set; } = "wod.events";

    /// <summary>Consumer group id. Default <c>wod-consumers</c>.</summary>
    public string GroupId { get; set; } = "wod-consumers";

    /// <summary>Dead-letter topic — Kafka has no native DLQ, so exhausted/poison messages are re-produced here. Default <c>wod.events.dlq</c>.</summary>
    public string DeadLetterTopic { get; set; } = "wod.events.dlq";

    /// <summary>How long the consumer waits before it picks up a record again whose settlement failed (its dead-letter produce failed). Default 1 second.</summary>
    public TimeSpan RedeliveryBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Route each message to the topic <see cref="ITopologyService"/> resolves from it — the message type's stable
    /// token for a publish, <see cref="EventEnvelopeModel.Destination"/> for an explicit
    /// <see cref="IEventBus.SendAsync{TEvent}"/> — instead of producing everything to <see cref="Topic"/>. Default
    /// false, which keeps an existing deployment on its single topic.
    /// </summary>
    /// <remarks>
    ///   - migrate consumers first
    ///   - a consumer with this on subscribes to <see cref="Topic"/> as well as every routed topic
    ///   - turn it on for the producers once every consumer is across (rollout in <c>Kafka.md</c>)
    /// </remarks>
    public bool RouteByDestination { get; set; }
}
