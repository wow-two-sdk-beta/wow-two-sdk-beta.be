using AwesomeAssertions;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Testcontainers.Kafka;
using WoD.Sdk.Beta.Be.Messaging.InMemory;
using WoD.Sdk.Beta.Be.Messaging.Kafka;
using WoD.Sdk.Beta.Be.Messaging.Reliability;
using WoD.Sdk.Beta.Be.Messaging.Serialization.Serializers;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>
/// How the Kafka consumer behaves when it cannot settle a record. The dead-letter topic name is illegal, so every dead-letter
/// produce fails the way an outage of the dead-letter path would.
/// </summary>
public sealed class KafkaSettlementTests : IAsyncLifetime
{
    private const string UnproduceableTopic = "dead letter!";

    private readonly KafkaContainer _container = new KafkaBuilder().WithImage("confluentinc/cp-kafka:7.5.0").Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    [Fact]
    public async Task A_record_whose_dead_letter_produce_failed_is_consumed_again_under_the_same_id()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var topic = "t-" + suffix;
        using var host = await StartHostAsync(topic, suffix);
        var probe = host.Services.GetRequiredService<RedeliveryProbe>();
        var body = host.Services.GetRequiredService<IMessageSerializer>().Serialize(new RedeliveryProbeEvent { Value = "v" }, typeof(RedeliveryProbeEvent));

        // A producer that stamps no message id: a fresh random id per delivery would defeat the inbox.
        await ProduceAsync(topic, typeof(RedeliveryProbeEvent).FullName!, body);

        try
        {
            await WaitUntilAsync(() => probe.Ids.Count >= 2, TimeSpan.FromSeconds(90));
            probe.Ids.Count.Should().BeGreaterThanOrEqualTo(2); // the consumer position moved back instead of skipping the record
            probe.Ids.Distinct().Should().ContainSingle().Which.Should().StartWith("kafka:" + topic + ":");
        }
        finally
        {
            await host.StopAsync(); // a failed assertion must not leave the consume thread running into the host's disposal
        }
    }

    [Fact]
    public async Task A_failed_dead_letter_produce_for_an_unparseable_record_does_not_stop_the_host_and_seeks_back_to_the_record()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var topic = "t-" + suffix;
        using var logs = new RecordingLoggerProvider();
        using var host = await StartHostAsync(topic, suffix, logs);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

        await ProduceAsync(topic, "no.such.Type", [1, 2, 3]);

        try
        {
            // 6402 is written each time the record is consumed: a second one means the position moved back to it after the failed produce.
            await WaitUntilAsync(() => logs.Entries.Count(entry => entry.EventId == 6402) >= 2, TimeSpan.FromSeconds(90));

            logs.Entries.Count(entry => entry.EventId == 6402).Should().BeGreaterThanOrEqualTo(2);
            logs.Entries.Count(entry => entry.EventId == 6405).Should().BeGreaterThanOrEqualTo(2); // the dead-letter produce failed each time and was logged, not thrown
            logs.Entries.Should().NotContain(entry => entry.EventId == 6406); // the seek itself did not fail
            lifetime.ApplicationStopping.IsCancellationRequested.Should().BeFalse();
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private async Task<IHost> StartHostAsync(string topic, string suffix, RecordingLoggerProvider? logs = null)
    {
        var builder = Host.CreateApplicationBuilder();
        if (logs is not null)
            builder.Logging.AddProvider(logs);

        builder.Services.AddScannedHandlerDependencies();
        builder.Services.AddKafkaEventBus(
            o =>
            {
                o.BootstrapServers = _container.GetBootstrapAddress();
                o.Topic = topic;
                o.GroupId = "g-" + suffix;
                o.DeadLetterTopic = UnproduceableTopic;
                o.RedeliveryBackoff = TimeSpan.FromMilliseconds(100);
            },
            typeof(PingHandler).Assembly);
        builder.Services.Configure<InMemoryEventBusOptions>(r => r.Retry = new RetryConfig { MaxAttempts = 1, Backoff = BackoffKind.None });

        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private async Task ProduceAsync(string topic, string eventType, byte[] body)
    {
        using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = _container.GetBootstrapAddress() }).Build();
        var headers = new Headers
        {
            { MessageHeaderConstants.EventType, System.Text.Encoding.UTF8.GetBytes(eventType) },
            { MessageHeaderConstants.ContentType, System.Text.Encoding.UTF8.GetBytes("application/json") },
        };
        await producer.ProduceAsync(topic, new Message<string, byte[]> { Key = "k", Value = body, Headers = headers });
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!condition() && !cts.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromMilliseconds(200));
    }
}
