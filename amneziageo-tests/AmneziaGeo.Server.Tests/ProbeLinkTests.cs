using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Probe;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class ProbeLinkTests
{
    private const uint Mark = 0xa606;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    private int _marks;

    [Fact]
    public async Task SendsDnsThroughTheMarkedSocket()
    {
        using var limit = Limit();
        var ct = limit.Token;
        var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
        using var server = new UdpClient(endpoint);
        var local = (IPEndPoint)server.Client.LocalEndPoint!;
        var target = new ProbeTarget(ProbeMethod.Dns, local);
        var link = Link();
        var probe = link.ReachAsync(target, Mark, Budget, ct);
        var request = await server.ReceiveAsync(ct).ConfigureAwait(false);
        var answer = request.Buffer;
        answer[2] |= 0x80;
        await server.SendAsync(answer, request.RemoteEndPoint, ct).ConfigureAwait(false);
        var result = await probe.ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Reached, result);
        Assert.Equal(1, _marks);
    }

    [Fact]
    public async Task ARefusedTcpConnectionRecoversAfterListening()
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var local = new IPEndPoint(IPAddress.Loopback, 0);
        server.Bind(local);
        var endpoint = (IPEndPoint)server.LocalEndPoint!;
        var target = new ProbeTarget(ProbeMethod.Tcp, endpoint);
        var link = Link();
        var refused = await link.ReachAsync(target, Mark, Budget, ct).ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Missed, refused);
        server.Listen();
        var reached = await link.ReachAsync(target, Mark, Budget, ct).ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Reached, reached);
        Assert.Equal(2, _marks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TcpGreetingRequiresDataFromTheService(bool replies)
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var target = new ProbeTarget(ProbeMethod.TcpGreeting, endpoint);
        var link = Link();
        var probe = link.ReachAsync(target, Mark, Budget, ct);
        using var peer = await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        Assert.False(probe.IsCompleted);
        Assert.Equal(0, peer.Available);
        if (replies)
        {
            var greeting = "Ready"u8.ToArray();
            var stream = peer.GetStream();
            await stream.WriteAsync(greeting, ct).ConfigureAwait(false);
        }
        else
        {
            peer.Client.Shutdown(SocketShutdown.Send);
        }

        var outcome = await probe.ConfigureAwait(false);
        var expected = replies ? ProbeOutcome.Reached : ProbeOutcome.Missed;
        Assert.Equal(expected, outcome);
        Assert.Equal(1, _marks);
    }

    [Fact]
    public async Task CancellingTheGreetingWaitStopsTheProbe()
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var target = new ProbeTarget(ProbeMethod.TcpGreeting, endpoint);
        var link = Link();
        var probe = link.ReachAsync(target, Mark, Budget, ct);
        using var peer = await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        await limit.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(ProbeMethod.Http, 200)]
    [InlineData(ProbeMethod.Http, 301)]
    [InlineData(ProbeMethod.Http, 503)]
    [InlineData(ProbeMethod.Https, 200)]
    [InlineData(ProbeMethod.Https, 302)]
    [InlineData(ProbeMethod.Https, 404)]
    public async Task UsesHeadWithoutReadingTheBodyOrFollowingRedirects(ProbeMethod method, int status)
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var target = Target(method, endpoint);
        using var fixture = new ProxyTlsFixture("127.0.0.1");
        var link = Link(fixture.Certificate);
        var probe = link.ReachAsync(target, Mark, Budget, ct);
        using var client = await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var stream = client.GetStream();
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        if (method == ProbeMethod.Https)
        {
            var options = new SslServerAuthenticationOptions { ServerCertificate = fixture.Certificate };
            await tls.AuthenticateAsServerAsync(options, ct).ConfigureAwait(false);
        }

        var channel = method == ProbeMethod.Https ? (Stream)tls : stream;
        using var reader = new StreamReader(channel, Encoding.ASCII, leaveOpen: true);
        var request = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        Assert.Equal("HEAD /Health HTTP/1.1", request);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { Length: > 0 })
        {
        }

        var location = target.Url!.GetLeftPart(UriPartial.Authority);
        var text = $"HTTP/1.1 {status} Probe\r\nLocation: {location}/redirect\r\nContent-Length: 10000\r\n\r\n";
        var headers = Encoding.ASCII.GetBytes(text);
        await channel.WriteAsync(headers, ct).ConfigureAwait(false);
        var result = await probe.ConfigureAwait(false);
        var expected = status == 200 ? ProbeOutcome.Reached : ProbeOutcome.Missed;
        Assert.Equal(expected, result);
        Assert.Equal(1, _marks);
        var redirected = server.Pending();
        Assert.False(redirected);
    }

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.0.0.2", true)]
    public async Task RejectsUntrustedOrMismatchedCertificates(string host, bool trusted)
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var target = Target(ProbeMethod.Https, endpoint);
        using var fixture = new ProxyTlsFixture(host);
        var anchor = trusted ? fixture.Certificate : null;
        var link = Link(anchor);
        var probe = link.ReachAsync(target, Mark, Budget, ct);
        using var client = await server.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var stream = client.GetStream();
        using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        var options = new SslServerAuthenticationOptions { ServerCertificate = fixture.Certificate };
        var sent = 0;
        await Record.ExceptionAsync(async () =>
        {
            await tls.AuthenticateAsServerAsync(options, ct).ConfigureAwait(false);
            var buffer = new byte[1];
            sent = await tls.ReadAsync(buffer, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
        Assert.Equal(0, sent);
        var result = await probe.ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Missed, result);
        Assert.Equal(1, _marks);
    }

    [Theory]
    [InlineData(ProbeMethod.Dns)]
    [InlineData(ProbeMethod.TcpGreeting)]
    [InlineData(ProbeMethod.Tcp)]
    [InlineData(ProbeMethod.Http)]
    [InlineData(ProbeMethod.Https)]
    public async Task NeverConnectsWithoutTheSelectedMarkAndPropagatesCancellation(ProbeMethod method)
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var target = Target(method, endpoint);
        var allowed = Link();
        var expired = await allowed.ReachAsync(target, Mark, TimeSpan.Zero, ct).ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Missed, expired);
        Assert.Equal(0, _marks);
        var policy = new X509ChainPolicy();
        var link = new ProbeLink(NullLogger<ProbeLink>.Instance, (_, _) => false, policy);
        var result = await link.ReachAsync(target, Mark, Budget, ct).ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Missed, result);
        var connected = server.Pending();
        Assert.False(connected);
        await limit.CancelAsync().ConfigureAwait(false);
        var cancelled = link.ReachAsync(target, Mark, Budget, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(ProbeMethod.Dns)]
    [InlineData(ProbeMethod.TcpGreeting)]
    [InlineData(ProbeMethod.Http)]
    [InlineData(ProbeMethod.Https)]
    public async Task TimesOutWhenThePeerDoesNotReply(ProbeMethod method)
    {
        using var limit = Limit();
        var ct = limit.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var endpoint = (IPEndPoint)server.LocalEndpoint;
        var local = new IPEndPoint(IPAddress.Loopback, 0);
        using var udp = new UdpClient(local);
        var peer = method == ProbeMethod.Dns ? (IPEndPoint)udp.Client.LocalEndPoint! : endpoint;
        var target = Target(method, peer);
        var timeout = TimeSpan.FromMilliseconds(250);
        var link = Link();
        var result = await link.ReachAsync(target, Mark, timeout, ct).ConfigureAwait(false);
        Assert.Equal(ProbeOutcome.Missed, result);
        Assert.Equal(1, _marks);
    }

    private static CancellationTokenSource Limit()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget = TimeSpan.FromSeconds(10);
        source.CancelAfter(budget);
        return source;
    }

    private static ProbeTarget Target(ProbeMethod method, IPEndPoint endpoint)
    {
        var scheme = method == ProbeMethod.Https ? "https" : "http";
        var text = $"{scheme}://{endpoint}/Health";
        var url = method is ProbeMethod.Http or ProbeMethod.Https ? new Uri(text) : null;
        return new ProbeTarget(method, endpoint, url);
    }

    private ProbeLink Link(X509Certificate2? anchor = null)
    {
        var roots = new X509Certificate2Collection();
        if (anchor is not null)
        {
            roots.Add(anchor);
        }

        var policy = DnsTlsLinks.Trusting(roots);
        policy.DisableCertificateDownloads = true;
        return new ProbeLink(NullLogger<ProbeLink>.Instance, SetMark, policy);
    }

    private bool SetMark(Socket socket, uint mark)
    {
        Assert.False(socket.IsBound);
        Assert.Equal(Mark, mark);
        _marks++;
        return true;
    }
}
