using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using AmneziaGeo.Server.Routing.Outbound;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Routing.Probe;

public interface IProbeLink
{
    Task<ProbeOutcome> ReachAsync(
        ProbeTarget target,
        uint mark,
        TimeSpan wait,
        CancellationToken ct);
}

public sealed class ProbeLink : IProbeLink
{
    private const int MaxAnswer = 1500;
    private readonly ILogger<ProbeLink> _logger;
    private readonly Func<Socket, uint, bool> _mark = ApplyMark;
    private readonly X509ChainPolicy _policy = new()
    {
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck,
    };

    /// <summary>
    /// ctor
    /// </summary>
    public ProbeLink(ILogger<ProbeLink> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal ProbeLink(
        ILogger<ProbeLink> logger,
        Func<Socket, uint, bool> mark,
        X509ChainPolicy policy)
        : this(logger)
    {
        _mark = mark;
        _policy = policy;
    }

    public async Task<ProbeOutcome> ReachAsync(
        ProbeTarget target,
        uint mark,
        TimeSpan wait,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ct.ThrowIfCancellationRequested();
        if (wait <= TimeSpan.Zero)
        {
            return ProbeOutcome.Missed;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(wait);
        var token = deadline.Token;
        try
        {
            var family = target.Server.AddressFamily;
            var dns = target.Method == ProbeMethod.Dns;
            var kind = dns ? SocketType.Dgram : SocketType.Stream;
            var protocol = dns ? ProtocolType.Udp : ProtocolType.Tcp;
            using var socket = new Socket(family, kind, protocol);
            if (!_mark(socket, mark))
            {
                return ProbeOutcome.Missed;
            }

            token.ThrowIfCancellationRequested();
            await socket.ConnectAsync(target.Server, token).ConfigureAwait(false);
            if (dns)
            {
                return await AskAsync(socket, token).ConfigureAwait(false);
            }

            if (target.Method == ProbeMethod.Tcp)
            {
                return ProbeOutcome.Reached;
            }

            if (target.Method == ProbeMethod.TcpGreeting)
            {
                var greeting = new byte[1];
                var received = await socket.ReceiveAsync(greeting, SocketFlags.None, token).ConfigureAwait(false);
                return received > 0 ? ProbeOutcome.Reached : ProbeOutcome.Missed;
            }

            return await RequestAsync(socket, target.Url!, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Probe failed for {Method}", target.Method);
            ct.ThrowIfCancellationRequested();
            return ProbeOutcome.Missed;
        }
    }

    private static bool ApplyMark(Socket socket, uint mark) =>
        OperatingSystem.IsLinux() && mark is >= OutboundRules.FirstMark and <= OutboundRules.LastMark
        && OutboundMark.Put(socket, mark);

    private static async Task<ProbeOutcome> AskAsync(Socket socket, CancellationToken ct)
    {
        var id = ProbeQuestion.Id();
        var packet = ProbeQuestion.Packet(ProbeDefaults.Name, id);
        await socket.SendAsync(packet, SocketFlags.None, ct).ConfigureAwait(false);
        var answer = new byte[MaxAnswer];
        while (true)
        {
            var read = await socket.ReceiveAsync(answer, SocketFlags.None, ct).ConfigureAwait(false);
            var body = answer.AsSpan(0, read);
            if (ProbeQuestion.Answers(body, id))
            {
                return ProbeOutcome.Reached;
            }
        }
    }

    private async Task<ProbeOutcome> RequestAsync(Socket socket, Uri address, CancellationToken ct)
    {
        var policy = _policy.Clone();
        var tls = new SslClientAuthenticationOptions { CertificateChainPolicy = policy };
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, _) =>
            {
                var stream = new NetworkStream(socket, ownsSocket: true);
                return ValueTask.FromResult<Stream>(stream);
            },
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
            SslOptions = tls,
        };
        using var client = new HttpMessageInvoker(handler, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Head, address);
        request.Headers.ConnectionClose = true;
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? ProbeOutcome.Reached : ProbeOutcome.Missed;
    }
}
