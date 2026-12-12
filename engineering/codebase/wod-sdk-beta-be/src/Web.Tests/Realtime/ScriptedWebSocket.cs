using System.Net.WebSockets;

namespace WoD.Sdk.Beta.Be.Web.Tests.Realtime;

/// <summary>A WebSocket that delivers prepared frames, then a close frame, and records how the reader closed it.</summary>
public sealed class ScriptedWebSocket : WebSocket
{
    private readonly Queue<(byte[] Bytes, WebSocketMessageType Type, bool EndOfMessage)> _frames = new();
    private WebSocketState _state = WebSocketState.Open;

    /// <summary>Gets the close status the reader closed the socket with, if it did.</summary>
    public WebSocketCloseStatus? ClosedWith { get; private set; }

    public override WebSocketCloseStatus? CloseStatus => ClosedWith;

    public override string? CloseStatusDescription => null;

    public override WebSocketState State => _state;

    public override string? SubProtocol => null;

    /// <summary>Queues one frame for the reader.</summary>
    /// <param name="bytes">The frame's payload.</param>
    /// <param name="endOfMessage">Whether the frame ends its message.</param>
    /// <param name="type">The frame's message type.</param>
    public ScriptedWebSocket Frame(byte[] bytes, bool endOfMessage, WebSocketMessageType type = WebSocketMessageType.Text)
    {
        _frames.Enqueue((bytes, type, endOfMessage));
        return this;
    }

    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        if (!_frames.TryDequeue(out var frame))
            return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, WebSocketCloseStatus.NormalClosure, string.Empty));

        frame.Bytes.CopyTo(buffer.Array!, buffer.Offset);
        return Task.FromResult(new WebSocketReceiveResult(frame.Bytes.Length, frame.Type, frame.EndOfMessage));
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        ClosedWith = closeStatus;
        _state = WebSocketState.CloseSent;
        return Task.CompletedTask;
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        => CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public override void Abort() => _state = WebSocketState.Aborted;

    public override void Dispose() => _state = WebSocketState.Closed;
}
