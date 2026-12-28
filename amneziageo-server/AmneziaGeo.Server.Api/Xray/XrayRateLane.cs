using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Api.Traffic;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Shares one pair of speed limits across all connections of a profile.
/// </summary>
internal sealed class XrayRateLane : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Lock _sync = new();
    private readonly HashSet<CancellationTokenSource> _sessions = [];
    private readonly Pace _upload = new();
    private readonly Pace _download = new();
    private readonly ILogger _log;
    private readonly int _target;
    private readonly Task _loop;
    private bool _blocked;
    private volatile bool _stopped;

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayRateLane(
        int target,
        ProfileRate rate,
        ILogger log)
    {
        _target = target;
        _log = log;
        Set(rate);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = ListenAsync();
    }

    internal int Port { get; }

    internal bool Running => !_loop.IsCompleted;

    internal void Set(ProfileRate rate)
    {
        _upload.Set(rate.Upload);
        _download.Set(rate.Download);
        var pending = SwapBlocked(rate.Blocked);
        Cancel(pending);
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
        var pending = SwapBlocked(true);
        Cancel(pending);
    }

    private CancellationTokenSource[] SwapBlocked(bool blocked)
    {
        lock (_sync)
        {
            _blocked = blocked;
            return blocked ? [.. _sessions] : [];
        }
    }

    private void Cancel(CancellationTokenSource[] pending)
    {
        foreach (var session in pending)
        {
            try
            {
                session.Cancel();
            }
            catch (ObjectDisposedException ex)
            {
                _log.LogDebug(ex, "Local Xray stream already closed");
            }
        }
    }

    private async Task ListenAsync()
    {
        while (!_stopped)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                var session = new CancellationTokenSource();
                lock (_sync)
                {
                    if (_blocked || _stopped)
                    {
                        client.Dispose();
                        session.Dispose();
                        continue;
                    }
                    _sessions.Add(session);
                }
                _ = RelayAsync(client, session);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (_stopped)
                {
                    _log.LogDebug(ex, "Stopped the Xray traffic listener");
                    return;
                }
                _log.LogWarning(ex, "Could not accept a local Xray stream");
                var pause = TimeSpan.FromMilliseconds(250);
                await Task.Delay(pause).ConfigureAwait(false);
            }
        }
    }

    private async Task RelayAsync(
        TcpClient client,
        CancellationTokenSource session)
    {
        try
        {
            using var server = new TcpClient(AddressFamily.InterNetwork);
            var ct = session.Token;
            client.NoDelay = true;
            server.NoDelay = true;
            await server.ConnectAsync(IPAddress.Loopback, _target, ct).ConfigureAwait(false);
            var upstream = CopyAsync(client, server, _upload, session);
            var downstream = CopyAsync(server, client, _download, session);
            await Task.WhenAll(upstream, downstream).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or InvalidOperationException)
        {
            _log.LogDebug(ex, "Closed a local Xray stream");
        }
        finally
        {
            lock (_sync)
            {
                _sessions.Remove(session);
            }
            client.Dispose();
            session.Dispose();
        }
    }

    private static async Task CopyAsync(
        TcpClient source,
        TcpClient target,
        Pace rate,
        CancellationTokenSource session)
    {
        const int bufferSize = 32 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var completed = false;
        try
        {
            var input = source.GetStream();
            var output = target.GetStream();
            var ct = session.Token;
            while (true)
            {
                var count = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (count == 0)
                {
                    target.Client.Shutdown(SocketShutdown.Send);
                    completed = true;
                    return;
                }

                var pending = buffer.AsMemory(0, count);
                while (!pending.IsEmpty)
                {
                    var take = await rate.TakeAsync(pending.Length, ct).ConfigureAwait(false);
                    var part = pending[..take];
                    await output.WriteAsync(part, ct).ConfigureAwait(false);
                    pending = pending[take..];
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (!completed)
            {
                session.Cancel();
            }
        }
    }

    private sealed class Pace
    {
        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _turn = new(1, 1);
        private long _rate;
        private double _credit;
        private long _last;

        internal void Set(long rate)
        {
            lock (_gate)
            {
                if (_rate != rate)
                {
                    _rate = rate;
                    _credit = 0;
                    _last = Stopwatch.GetTimestamp();
                }
            }
        }

        internal async ValueTask<int> TakeAsync(int bytes, CancellationToken ct)
        {
            if (Volatile.Read(ref _rate) == 0)
            {
                return bytes;
            }

            await _turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                while (true)
                {
                    var (take, wait) = Reserve(bytes);
                    if (take > 0)
                    {
                        return take;
                    }
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _turn.Release();
            }
        }

        private (int Bytes, int Wait) Reserve(int bytes)
        {
            lock (_gate)
            {
                if (_rate == 0)
                {
                    return (bytes, 0);
                }

                var now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(_last, now);
                var speed = _rate / 8d;
                var fraction = speed / 100d;
                var burstSize = 2 * fraction;
                var burst = Math.Max(1d, burstSize);
                var available = _credit + elapsed.TotalSeconds * speed;
                _credit = Math.Min(burst, available);
                _last = now;
                var quantum = Math.Max(1d, fraction);
                var chunk = (int)Math.Min(bytes, quantum);
                if (_credit >= chunk)
                {
                    _credit -= chunk;
                    return (chunk, 0);
                }
                var delay = (chunk - _credit) * 1000d / speed;
                var wait = (int)Math.Ceiling(delay);
                var interval = Math.Min(wait, 100);
                return (0, interval);
            }
        }
    }
}
