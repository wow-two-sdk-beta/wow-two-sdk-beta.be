using System.Reflection;
using AwesomeAssertions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using WoD.Sdk.Beta.Be.Messaging.RabbitMq;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>
/// The RabbitMQ dead-letter publisher when the confirmed publish to the dead-letter exchange fails: the message falls back to
/// the queue's native dead-letter exchange through a nack without requeue, and is never acked. The channel is a recording stand-in.
/// </summary>
public sealed class RabbitMqDeadLetterFallbackTests
{
    [Fact]
    public async Task A_failed_dead_letter_publish_falls_back_to_a_nack_without_requeue()
    {
        var (channel, calls) = RecordingChannel.Create(publishFails: true);

        await RabbitMqDeadLetterPublisher.DeadLetterAsync(channel, Delivery(5), "dlx", "rk", "boom", new InvalidOperationException("boom"), CancellationToken.None);

        calls.Should().Equal("publish:dlx:rk", "nack:5:multiple=False:requeue=False");
    }

    [Fact]
    public async Task A_confirmed_dead_letter_publish_acks_the_original_and_does_not_nack()
    {
        var (channel, calls) = RecordingChannel.Create(publishFails: false);

        await RabbitMqDeadLetterPublisher.DeadLetterAsync(channel, Delivery(6), "dlx", "rk", "boom", null, CancellationToken.None);

        calls.Should().Equal("publish:dlx:rk", "ack:6:multiple=False");
    }

    private static BasicDeliverEventArgs Delivery(ulong tag)
        => new("consumer", tag, redelivered: false, "ex", "rk", new BasicProperties(), new byte[] { 1, 2, 3 });

    /// <summary>An <see cref="IChannel"/> that records publish, ack and nack calls in order and fails the publish on demand; any other member does nothing.</summary>
    public class RecordingChannel : DispatchProxy
    {
        private List<string> _calls = [];
        private bool _publishFails;

        public static (IChannel Channel, List<string> Calls) Create(bool publishFails)
        {
            var channel = Create<IChannel, RecordingChannel>();
            var recorder = (RecordingChannel)(object)channel;
            recorder._publishFails = publishFails;
            return (channel, recorder._calls);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "BasicPublishAsync":
                    _calls.Add($"publish:{args![0]}:{args[1]}");
                    return _publishFails ? new ValueTask(Task.FromException(new InvalidOperationException("publish not confirmed"))) : default(ValueTask);
                case "BasicAckAsync":
                    _calls.Add($"ack:{args![0]}:multiple={args[1]}");
                    return ValueTask.CompletedTask;
                case "BasicNackAsync":
                    _calls.Add($"nack:{args![0]}:multiple={args[1]}:requeue={args[2]}");
                    return ValueTask.CompletedTask;
                default:
                    return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
            }
        }
    }
}
