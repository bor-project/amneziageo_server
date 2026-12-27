using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

[CollectionDefinition("Xray DNS", DisableParallelization = true)]
public sealed class XrayDnsCollection
{
}

[Collection("Xray DNS")]
public sealed class NativeXrayLiveDnsTests
{
    private const string Loopback = "127.0.0.1";
    private const string Tag = "dns-test";
    private const string Through = "forward.invalid";
    private const string ByIp = "target.invalid";

    [Fact]
    public async Task ResolvesDomainsForTheRouterAndFreedomThroughLocalTcp()
    {
        var core = CreateCore();
        await using var release = core.ConfigureAwait(false);
        var resolver = new Resolver();
        await using var stop = resolver.ConfigureAwait(false);
        using var target = Listen();
        using var inbound = Listen();
        var port = PortOf(inbound);
        var destination = PortOf(target);
        var config = Build(core.Port, resolver.Address, port, "tcp", Through, destination);
        var token = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var wait = TimeSpan.FromSeconds(20);
        timeout.CancelAfter(wait);
        var ct = timeout.Token;
        inbound.Stop();
        await core.ValidateAsync(config, ct).ConfigureAwait(false);
        await core.RestartAsync(config, ct).ConfigureAwait(false);

        var question = new XrayRouteQuestion(Tag, ByIp, false, destination, "tcp", "");
        var verdict = await core.TestAsync(question, ct).ConfigureAwait(false);
        Assert.True(verdict.Matched);
        Assert.Equal(XrayRouteBuilder.Block, verdict.Outbound);
        Assert.Contains(IPAddress.Loopback, verdict.Addresses);
        resolver.AssertAsked(ByIp, true);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
        using var sender = client.GetStream();
        var sent = new byte[] { 1, 4, 9 };
        await sender.WriteAsync(sent, ct).ConfigureAwait(false);
        using var accepted = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var reader = accepted.GetStream();
        var received = new byte[sent.Length];
        await reader.ReadExactlyAsync(received, ct).ConfigureAwait(false);
        Assert.Equal(sent, received);
        resolver.AssertAsked(Through, true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedirectsPort53ToTheSameResolver(bool tcp)
    {
        var core = CreateCore();
        await using var release = core.ConfigureAwait(false);
        var resolver = new Resolver();
        await using var stop = resolver.ConfigureAwait(false);
        using var inbound = Listen();
        var port = PortOf(inbound);
        var network = tcp ? "tcp" : "udp";
        var config = Build(core.Port, resolver.Address, port, network, Loopback, 53);
        var token = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        var limit = TimeSpan.FromSeconds(15);
        timeout.CancelAfter(limit);
        var ct = timeout.Token;
        inbound.Stop();
        await core.ValidateAsync(config, ct).ConfigureAwait(false);
        await core.RestartAsync(config, ct).ConfigureAwait(false);

        var question = new XrayRouteQuestion(Tag, Loopback, true, 53, network, "");
        var verdict = await core.TestAsync(question, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Dns, verdict.Outbound);
        var servers = new[] { $"{Loopback}:{port}" };
        var wait = TimeSpan.FromSeconds(5);
        using var upstream = new DnsUpstream(servers, wait);
        var domain = network + ".invalid";
        var query = DnsBuilder.Question(42, domain);
        var packet = await upstream.AskAsync(query, tcp, ct).ConfigureAwait(false);
        Assert.NotNull(packet);
        var answer = DnsMessage.Read(packet);
        Assert.NotNull(answer);
        Assert.Equal(domain, answer.Question);
        var address = Assert.Single(answer.Addresses);
        Assert.Equal(IPAddress.Loopback, address);
        resolver.AssertAsked(domain, tcp);
    }

    private static NativeXrayCore CreateCore()
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var options = new ConfigurationManager { ["Xray:Executable"] = binary };
        return new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
    }

    private static string Build(
        int apiPort,
        string resolver,
        int listenPort,
        string network,
        string address,
        int destination)
    {
        var state = new NativeXrayState();
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var id = Guid.NewGuid();
        var input = new XrayRouteInbound(id, Tag, Tag);
        var selector = XrayRouteBuilder.Selector(id);
        var direct = new RouteRule { Id = 1, Name = "Domain", Action = RouteAction.Direct, Targets = [Through] };
        var block = new RouteRule
        {
            Id = 2, Position = 1, Name = "Resolved IP", Action = RouteAction.Block, Targets = ["127.0.0.1/32"]
        };
        var plan = RoutePlan.Build([direct, block], [], index, [selector], DnsDefaults.Fresh);
        var change = XrayRouteBuilder.Build(state.Template, plan, [input], [], true, resolver, true);
        Assert.Empty(change.Issues);
        var document = change.Template;
        var configured = (string?)document["dns"]!["servers"]![0];
        var expected = "tcp+local://" + resolver;
        Assert.Equal(expected, configured);
        var settings = new JsonObject { ["address"] = address, ["port"] = destination, ["network"] = network };
        var inbound = new JsonObject
        {
            ["protocol"] = "dokodemo-door",
            ["tag"] = Tag,
            ["listen"] = Loopback,
            ["port"] = listenPort,
            ["settings"] = settings
        };
        document["inbounds"] = new JsonArray(inbound);
        document["api"] = new JsonObject
        {
            ["tag"] = "api",
            ["listen"] = $"{Loopback}:{apiPort}",
            ["services"] = new JsonArray("StatsService", "RoutingService")
        };
        document["stats"] = new JsonObject();
        return document.ToJsonString();
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private sealed class Resolver : IAsyncDisposable
    {
        private readonly ConcurrentQueue<(string Name, bool Tcp)> _queries = new();
        private readonly DnsServer _server;

        /// <summary>
        /// ctor
        /// </summary>
        internal Resolver()
        {
            _server = new DnsServer(AnswerAsync);
            var addresses = new[] { IPAddress.Loopback };
            _server.Start(addresses, 0);
        }

        internal string Address => $"{Loopback}:{_server.Port}";

        internal void AssertAsked(string domain, bool tcp)
        {
            var expected = (domain, tcp);
            Assert.Contains(expected, _queries);
        }

        private Task<byte[]?> AnswerAsync(
            ReadOnlyMemory<byte> packet,
            bool tcp,
            IPAddress? from,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var query = DnsMessage.Read(packet.Span);
            if (query is null || !IPAddress.Loopback.Equals(from))
            {
                return Task.FromResult<byte[]?>(null);
            }
            var seen = (query.Question, tcp);
            _queries.Enqueue(seen);
            var record = new Told(query.Question, DnsRecordType.A, 30, Loopback);
            var records = query.Type == DnsRecordType.A ? new[] { record } : [];
            var answer = DnsBuilder.Answer(query.Id, query.Question, query.Type, records);
            return Task.FromResult<byte[]?>(answer);
        }

        public ValueTask DisposeAsync() => _server.DisposeAsync();
    }
}
