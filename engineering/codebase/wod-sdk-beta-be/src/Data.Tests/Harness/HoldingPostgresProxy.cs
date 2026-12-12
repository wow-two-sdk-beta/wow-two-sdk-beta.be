using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WoD.Sdk.Beta.Be.Data.Tests.Harness;

/// <summary>A TCP proxy in front of the test database that holds the first client message containing a marker until released.</summary>
/// <remarks>The connection string must disable SSL, so the marker is readable on the wire.</remarks>
public sealed class HoldingPostgresProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly byte[] _marker;
    private readonly Task _accepting;
    private int _holding;

    /// <summary>Starts listening on a free loopback port.</summary>
    /// <param name="upstreamHost">The database host.</param>
    /// <param name="upstreamPort">The database port.</param>
    /// <param name="marker">The text whose first appearance in a client message is held.</param>
    public HoldingPostgresProxy(string upstreamHost, int upstreamPort, string marker)
    {
        _upstreamHost = upstreamHost;
        _upstreamPort = upstreamPort;
        _marker = Encoding.UTF8.GetBytes(marker);
        _listener.Start();
        _accepting = AcceptAsync();
    }

    /// <summary>The loopback port clients connect to.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Completes when a message carrying the marker is being held back from the database.</summary>
    public Task Held => _held.Task;

    /// <summary>Forwards the held message.</summary>
    public void Release() => _release.TrySetResult();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _accepting;
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
            var upstream = new TcpClient();
            await upstream.ConnectAsync(_upstreamHost, _upstreamPort, _stop.Token);
            _ = PumpAsync(client, upstream, holdMarker: true);
            _ = PumpAsync(upstream, client, holdMarker: false);
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, bool holdMarker)
    {
        try
        {
            var buffer = new byte[16 * 1024];
            NetworkStream source = from.GetStream();
            NetworkStream target = to.GetStream();
            int read;
            while ((read = await source.ReadAsync(buffer, _stop.Token)) > 0)
            {
                if (holdMarker && buffer.AsSpan(0, read).IndexOf(_marker) >= 0 && Interlocked.CompareExchange(ref _holding, 1, 0) == 0)
                {
                    _held.TrySetResult();
                    await _release.Task;
                }

                await target.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or SocketException)
        {
        }
        finally
        {
            from.Dispose();
            to.Dispose();
        }
    }
}
