using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Restores the destination before sending a stream through the selected Xray outbound.
/// </summary>
internal sealed class XrayStandInRelay : IDisposable
{
    private const int HeaderSize = 26;
    private static readonly TimeSpan Handshake = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DnsIdle = TimeSpan.FromSeconds(30);
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly XrayStandIns _names;
    private readonly ILogger _log;
    private readonly Func<XrayRouteQuestion, CancellationToken, Task<XrayRouteResult>> _route;
    private readonly XrayStandInRoutes _routes;
    private readonly int _returnPort;
    private int _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayStandInRelay(
        XrayStandIns names,
        ILogger log,
        Func<XrayRouteQuestion, CancellationToken, Task<XrayRouteResult>> route)
    {
        _names = names;
        _log = log;
        _route = route;
        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        _returnPort = ((IPEndPoint)reserved.LocalEndpoint).Port;
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _routes = new XrayStandInRoutes(port, _returnPort);
        _ = ListenAsync(_stop.Token);
    }

    internal string Build(string body) => _routes.Build(body);

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var socket = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleAsync(socket, ct);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                {
                    _log.LogDebug(ex, "Stopped the Xray name listener");
                    return;
                }
                _log.LogWarning(ex, "Could not accept a local Xray name request");
                var interval = TimeSpan.FromMilliseconds(250);
                await Task.Delay(interval).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleAsync(TcpClient source, CancellationToken ct)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var client = source;
        try
        {
            session.CancelAfter(Handshake);
            var stop = session.Token;
            client.NoDelay = true;
            var stream = client.GetStream();
            var header = new byte[HeaderSize];
            var prefix = header.AsMemory(0, 21);
            await stream.ReadExactlyAsync(prefix, stop).ConfigureAwait(false);
            if (header[0] != 0 || header[17] != 0 || header[18] is not (1 or 2 or 3))
            {
                return;
            }

            var token = header.AsSpan(1, 16);
            var credential = new Guid(token, bigEndian: true);
            if (!_routes.TrySource(credential, out var id))
            {
                return;
            }

            var datagrams = default(XrayStandInDatagrams);
            if (header[18] == 3)
            {
                datagrams = await XrayStandInDatagrams.OpenAsync(stream, header, stop).ConfigureAwait(false);
                if (datagrams is null)
                {
                    return;
                }
            }
            else
            {
                var suffix = header.AsMemory(21);
                await stream.ReadExactlyAsync(suffix, stop).ConfigureAwait(false);
                if (header[21] != 1)
                {
                    return;
                }
            }

            var portField = header.AsSpan(19);
            var addressField = header.AsSpan(22);
            var port = BinaryPrimitives.ReadUInt16BigEndian(portField);
            var address = new IPAddress(addressField);
            var tcp = header[18] == 1;
            if (address.Equals(XrayStandIns.ResolverAddress))
            {
                if (port == 53)
                {
                    await ServeAsync(stream, session, id, tcp).ConfigureAwait(false);
                }
                return;
            }

            var query = _names.Destination(id, address, port, tcp);
            if (query is null)
            {
                return;
            }

            var verdict = await _route(query, stop).ConfigureAwait(false);
            if (_routes.Token(verdict.Outbound) is not { } returnToken
                || query != _names.Destination(id, address, port, tcp))
            {
                return;
            }

            var real = IPAddress.Parse(query.Host);
            var routeKey = header.AsSpan(1, 16);
            var target = header.AsSpan(22);
            returnToken.TryWriteBytes(routeKey, bigEndian: true, out _);
            real.TryWriteBytes(target, out _);
            using var back = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            await back.ConnectAsync(IPAddress.Loopback, _returnPort, stop).ConfigureAwait(false);
            var upstream = back.GetStream();
            await upstream.WriteAsync(header, stop).ConfigureAwait(false);
            session.CancelAfter(Timeout.Infinite);
            var send = PumpAsync(client, back, session, datagrams, true);
            var receive = PumpAsync(back, client, session, datagrams, false);
            await Task.WhenAll(send, receive).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException
            or ObjectDisposedException or OperationCanceledException or XrayFailure)
        {
            _log.LogDebug(ex, "Closed a local Xray name request");
        }
    }

    private async Task ServeAsync(
        NetworkStream stream,
        CancellationTokenSource session,
        Guid id,
        bool tcp)
    {
        var ct = session.Token;
        var length = new byte[2];
        await stream.WriteAsync(length, ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            session.CancelAfter(DnsIdle);
            await stream.ReadExactlyAsync(length, ct).ConfigureAwait(false);
            var count = BinaryPrimitives.ReadUInt16BigEndian(length);
            var query = new byte[count];
            await stream.ReadExactlyAsync(query, ct).ConfigureAwait(false);
            var reply = await _names.AnswerAsync(id, query, tcp, ct).ConfigureAwait(false);
            if (reply is not { Length: > 0 and <= ushort.MaxValue })
            {
                return;
            }
            var size = (ushort)reply.Length;
            BinaryPrimitives.WriteUInt16BigEndian(length, size);
            await stream.WriteAsync(length, ct).ConfigureAwait(false);
            await stream.WriteAsync(reply, ct).ConfigureAwait(false);
        }
    }

    private static async Task PumpAsync(
        TcpClient source,
        TcpClient target,
        CancellationTokenSource session,
        XrayStandInDatagrams? datagrams,
        bool upstream)
    {
        var done = false;
        try
        {
            var input = source.GetStream();
            var output = target.GetStream();
            if (datagrams is not null)
            {
                await datagrams.ForwardAsync(input, output, upstream, session.Token).ConfigureAwait(false);
                return;
            }
            await input.CopyToAsync(output, session.Token).ConfigureAwait(false);
            target.Client.Shutdown(SocketShutdown.Send);
            done = true;
        }
        finally
        {
            if (!done)
            {
                session.Cancel();
            }
        }
    }

    public void Dispose()
    {
        var disposed = Interlocked.Exchange(ref _disposed, 1);
        if (disposed != 0)
        {
            return;
        }

        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
