using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AmneziaGeo.Server.Routing.Dns;

/// <summary>
/// Takes the questions of the clients on the addresses of the tunnels.
/// </summary>
public sealed class DnsServer : IAsyncDisposable
{
    private const int PacketLimit = 4096;

    private readonly Func<ReadOnlyMemory<byte>, bool, IPAddress?, CancellationToken, Task<byte[]?>> _answer;

    private readonly List<Socket> _sockets = [];

    private CancellationTokenSource? _life;

    /// <summary>
    /// ctor
    /// </summary>
    public DnsServer(DnsResolver resolver)
    {
        _answer = resolver.AnswerAsync;
    }

    /// <summary>
    /// ctor
    /// </summary>
    public DnsServer(Func<ReadOnlyMemory<byte>, bool, IPAddress?, CancellationToken, Task<byte[]?>> answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        _answer = answer;
    }

    /// <summary>
    /// Tells whether the resolver holds its sockets.
    /// </summary>
    public bool IsRunning => _life is not null;

    /// <summary>
    /// Returns the port shared by UDP and TCP.
    /// </summary>
    public int Port { get; private set; }

    /// <summary>
    /// Takes the addresses that are on the host and starts answering on them.
    /// </summary>
    public IReadOnlyList<IPAddress> Start(IReadOnlyList<IPAddress> addresses, int port)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        Stop();
        var life = new CancellationTokenSource();
        var taken = new List<IPAddress>();
        var refused = default(SocketException);
        foreach (var address in addresses)
        {
            for (var attempt = 1; ; attempt++)
            {
                var first = _sockets.Count;
                try
                {
                    port = Open(address, port, life.Token);
                    taken.Add(address);
                    break;
                }
                catch (SocketException ex)
                {
                    refused = ex;
                    Close(first);
                    if (port != 0 || ex.SocketErrorCode != SocketError.AddressAlreadyInUse || attempt >= 3)
                    {
                        break;
                    }
                }
            }
        }

        if (taken.Count == 0)
        {
            life.Cancel();
            life.Dispose();
            Close();

            throw refused ?? new SocketException((int)SocketError.AddressNotAvailable);
        }

        Port = port;
        _life = life;

        return taken;
    }

    /// <summary>
    /// Drops the sockets and stops answering.
    /// </summary>
    public void Stop()
    {
        var life = _life;
        _life = null;
        Port = 0;
        if (life is not null)
        {
            life.Cancel();
            life.Dispose();
        }

        Close();
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Stop();

        return ValueTask.CompletedTask;
    }

    private int Open(IPAddress address, int port, CancellationToken token)
    {
        var point = new IPEndPoint(address, port);
        var packets = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        Bind(packets, point);
        var bound = (IPEndPoint)packets.LocalEndPoint!;
        var streams = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        Bind(streams, bound);
        streams.Listen(64);
        _ = Task.Run(() => PacketLoopAsync(packets, token), CancellationToken.None);
        _ = Task.Run(() => StreamLoopAsync(streams, token), CancellationToken.None);
        return bound.Port;
    }

    private void Bind(Socket socket, IPEndPoint point)
    {
        _sockets.Add(socket);
        if (point.AddressFamily == AddressFamily.InterNetworkV6)
        {
            socket.DualMode = false;
        }

        socket.Bind(point);
    }

    private async Task PacketLoopAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[PacketLimit];
        var from = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var taken = await socket.ReceiveFromAsync(buffer, SocketFlags.None, from, ct).ConfigureAwait(false);
                var question = buffer[..taken.ReceivedBytes];
                _ = Task.Run(() => ReplyAsync(socket, question, taken.RemoteEndPoint, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
            }
        }
    }

    private async Task ReplyAsync(Socket socket, byte[] question, EndPoint client, CancellationToken ct)
    {
        try
        {
            var from = (client as IPEndPoint)?.Address;
            var answer = await _answer(question, false, from, ct).ConfigureAwait(false);
            if (answer is not null)
            {
                await socket.SendToAsync(answer, SocketFlags.None, client, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private async Task StreamLoopAsync(Socket socket, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await socket.AcceptAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
            }
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        using var held = client;
        var from = (held.RemoteEndPoint as IPEndPoint)?.Address;
        var head = new byte[2];
        try
        {
            while (await FillAsync(held, head, ct).ConfigureAwait(false))
            {
                var question = new byte[BinaryPrimitives.ReadUInt16BigEndian(head)];
                if (question.Length == 0 || !await FillAsync(held, question, ct).ConfigureAwait(false))
                {
                    return;
                }

                var answer = await _answer(question, true, from, ct).ConfigureAwait(false);
                if (answer is null)
                {
                    return;
                }

                BinaryPrimitives.WriteUInt16BigEndian(head, (ushort)answer.Length);
                await held.SendAsync(head, SocketFlags.None, ct).ConfigureAwait(false);
                await held.SendAsync(answer, SocketFlags.None, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private static async Task<bool> FillAsync(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        var at = 0;
        while (at < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer[at..], SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            at += read;
        }

        return true;
    }

    private void Close(int first = 0)
    {
        for (var index = _sockets.Count - 1; index >= first; index--)
        {
            var socket = _sockets[index];
            _sockets.RemoveAt(index);
            try
            {
                socket.Dispose();
            }
            catch (SocketException)
            {
            }
        }
    }
}
