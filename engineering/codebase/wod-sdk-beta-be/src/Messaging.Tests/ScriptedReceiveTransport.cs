using WoD.Sdk.Beta.Be.Messaging.Transport;

namespace WoD.Sdk.Beta.Be.Messaging.Tests;

/// <summary>A receive transport that delivers one prepared message when started, then reports it settled.</summary>
public sealed class ScriptedReceiveTransport(ReceiveContext message) : IReceiveTransport
{
    private readonly TaskCompletionSource _delivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a task that completes once the pipeline returned from the delivery.</summary>
    public Task Delivered => _delivered.Task;

    public async ValueTask StartAsync(Func<ReceiveContext, CancellationToken, ValueTask> onMessage, CancellationToken cancellationToken)
    {
        await onMessage(message, cancellationToken);
        _delivered.TrySetResult();
    }

    public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
