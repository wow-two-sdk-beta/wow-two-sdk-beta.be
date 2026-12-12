using AwesomeAssertions;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using WoD.Sdk.Beta.Be.Messaging.Buses;
using WoD.Sdk.Beta.Be.Messaging.InMemory;
using WoD.Sdk.Beta.Be.Messaging.Nats;
using WoD.Sdk.Beta.Be.Messaging.Reliability;
using WoD.Sdk.Beta.Be.Messaging.Serialization.Serializers;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>
/// How the NATS consumer behaves when it cannot settle a message. The stream is created by the test and claims only the events
/// subject, so a publish to the dead-letter subject fails the way an outage of the dead-letter path would.
/// </summary>
public sealed class NatsSettlementTests : IAsyncLifetime
{
    private readonly IContainer _container = new ContainerBuilder()
        .WithImage("nats:2.10")
        .WithCommand("-js")
        .WithPortBinding(4222, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"))
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    private string Url => $"nats://{_container.Hostname}:{_container.GetMappedPublicPort(4222)}";

    [Fact]
    public async Task A_failed_dead_letter_publish_for_an_unparseable_message_does_not_stop_the_consumer()
    {
        var suffix = Guid.NewGuid().ToString("N");
        using var host = await StartHostAsync(suffix);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var collector = host.Services.GetRequiredService<EventCollector>();
        await Task.Delay(TimeSpan.FromSeconds(2)); // durable consumer provisioning + assignment

        await PublishRawAsync(suffix, [1, 2, 3], withHeaders: false); // no event type: unparseable, and its dead-letter publish fails
        await host.Services.GetRequiredService<IEventBus>().PublishAsync(new PingEvent { Value = "after" });

        (await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(30))).Should().BeTrue(); // the loop went on past the failed dead-letter
        lifetime.ApplicationStopping.IsCancellationRequested.Should().BeFalse();
        await host.StopAsync();
    }

    [Fact]
    public async Task An_id_less_message_keeps_its_id_when_the_server_redelivers_it()
    {
        var suffix = Guid.NewGuid().ToString("N");
        using var host = await StartHostAsync(suffix);
        var probe = host.Services.GetRequiredService<RedeliveryProbe>();
        var body = host.Services.GetRequiredService<IMessageSerializer>().Serialize(new RedeliveryProbeEvent { Value = "v" }, typeof(RedeliveryProbeEvent));
        await Task.Delay(TimeSpan.FromSeconds(2));

        // The handler throws and the dead-letter publish fails, so the message stays unacked and the server redelivers it after AckWait (30 s).
        await PublishRawAsync(suffix, body, withHeaders: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        while (probe.Ids.Count < 2 && !cts.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromMilliseconds(250));

        probe.Ids.Count.Should().BeGreaterThanOrEqualTo(2);
        probe.Ids.Distinct().Should().ContainSingle().Which.Should().StartWith($"nats:s-{suffix}:");
        await host.StopAsync();
    }

    private async Task<IHost> StartHostAsync(string suffix)
    {
        await using (var nats = new NatsConnection(new NatsOpts { Url = Url }))
        {
            // Claims the events subject only: the dead-letter subject has no stream, so publishing to it fails.
            await new NatsJSContext(nats).CreateStreamAsync(new StreamConfig($"s-{suffix}", [$"sub.{suffix}"]));
        }

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddScannedHandlerDependencies();
        builder.Services.AddNatsEventBus(
            o =>
            {
                o.Url = Url;
                o.Stream = $"s-{suffix}";
                o.Subject = $"sub.{suffix}";
                o.DurableConsumer = $"g-{suffix}";
                o.DeadLetterSubject = $"dlq.{suffix}";
            },
            typeof(PingHandler).Assembly);
        builder.Services.Configure<InMemoryEventBusOptions>(r => r.Retry = new RetryConfig { MaxAttempts = 1, Backoff = BackoffKind.None });

        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private async Task PublishRawAsync(string suffix, byte[] body, bool withHeaders)
    {
        await using var nats = new NatsConnection(new NatsOpts { Url = Url });
        var headers = withHeaders
            ? new NatsHeaders
            {
                [MessageHeaderConstants.EventType] = typeof(RedeliveryProbeEvent).FullName!,
                [MessageHeaderConstants.ContentType] = "application/json",
            }
            : null;
        await new NatsJSContext(nats).PublishAsync($"sub.{suffix}", body, headers: headers);
    }
}
