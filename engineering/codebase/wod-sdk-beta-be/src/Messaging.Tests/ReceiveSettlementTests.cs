using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using WoD.Sdk.Beta.Be.Messaging.Models;
using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>How the processing pipeline settles a message whose handler succeeded.</summary>
public sealed class ReceiveSettlementTests
{
    [Fact]
    public async Task A_handled_message_whose_acknowledge_fails_is_not_dead_lettered()
    {
        var context = new FailingAckReceiveContext(new EventEnvelopeModel
        {
            MessageId = "m-1",
            Body = new PingEvent { Value = "handled" },
            BodyType = typeof(PingEvent),
            Destination = "ping",
        });
        var transport = new ScriptedReceiveTransport(context);
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddScannedHandlerDependencies();
        builder.Services.AddInMemoryEventBus(typeof(PingHandler).Assembly);
        builder.Services.Replace(ServiceDescriptor.Singleton<IReceiveTransport>(transport));
        using var host = builder.Build();

        await host.StartAsync();
        await transport.Delivered.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync();

        host.Services.GetRequiredService<EventCollector>().Count.Should().Be(1); // the handler ran
        context.DeadLettered.Should().Be(0); // and a failed settlement did not move the handled message aside
    }
}
