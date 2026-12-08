using System.Net;
using System.Net.Sockets;

namespace Probe;

/// <summary>
/// A TCP proxy that sits between the bridge and the broker. It counts the bytes in both directions,
/// and it can freeze: it stops passing anything on, not even a closed connection, without closing a socket.
/// That is what a network looks like when a cable is pulled somewhere in the middle.
/// </summary>
public sealed class TcpTap : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly string _upstreamHost;
    private readonly int _upstreamPort;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpClient> _sockets = [];
    private TaskCompletionSource _open = Open();
    private long _toBroker;
    private long _fromBroker;

    public TcpTap(int port, string upstreamHost, int upstreamPort)
    {
        _upstreamHost = upstreamHost;
        _upstreamPort = upstreamPort;
        // IPv4 only, so clients should connect to 127.0.0.1, not localhost. On Windows "localhost" tries ::1 first,
        // and a refused connection there costs about 2 s before the IPv4 attempt.
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    public long BytesToBroker => Interlocked.Read(ref _toBroker);
    public long BytesFromBroker => Interlocked.Read(ref _fromBroker);

    public void ResetCounters()
    {
        Interlocked.Exchange(ref _toBroker, 0);
        Interlocked.Exchange(ref _fromBroker, 0);
    }

    public void Freeze() => _open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Unfreeze() => _open.TrySetResult();

    private static TaskCompletionSource Open()
    {
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        open.SetResult();
        return open;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = RelayAsync(client);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        using var upstream = new TcpClient { NoDelay = true };
        using (client)
        {
            client.NoDelay = true;
            lock (_sockets) _sockets.AddRange([client, upstream]);
            try
            {
                await upstream.ConnectAsync(_upstreamHost, _upstreamPort, _stop.Token);
                await Task.WhenAny(
                    PumpAsync(client.GetStream(), upstream.GetStream(), toBroker: true),
                    PumpAsync(upstream.GetStream(), client.GetStream(), toBroker: false));
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
            }
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to, bool toBroker)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int count;
            try
            {
                count = await from.ReadAsync(buffer, _stop.Token);
            }
            catch (IOException)
            {
                count = 0;
            }

            await _open.Task.WaitAsync(_stop.Token); // frozen: hold the bytes, and hold a close too
            if (count == 0) return;

            try
            {
                await to.WriteAsync(buffer.AsMemory(0, count), _stop.Token);
            }
            catch (IOException)
            {
                return;
            }
            if (toBroker) Interlocked.Add(ref _toBroker, count);
            else Interlocked.Add(ref _fromBroker, count);
        }
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_sockets)
            foreach (TcpClient socket in _sockets) socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
