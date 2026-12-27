using System.Net;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayDnsAdapterTests
{
    private const string First = "xray:10000000-0000-0000-0000-000000000001";
    private const string Second = "xray:10000000-0000-0000-0000-000000000002";
    private const string Client = "xray:20000000-0000-0000-0000-000000000001";
    private const string Name = "vpn.example.test";
    private static readonly HashSet<string> Clients = [Client];

    [Theory]
    [InlineData(false, DnsRecordType.A, "192.0.2.1")]
    [InlineData(false, DnsRecordType.Aaaa, "2001:db8::1")]
    [InlineData(true, DnsRecordType.A, "192.0.2.1")]
    [InlineData(true, DnsRecordType.Aaaa, "2001:db8::1")]
    public async Task PrivateQueriesUseTheConfirmedXrayPolicy(
        bool stream,
        DnsRecordType type,
        string expected)
    {
        using var upstream = new Witness();
        using var adapter = Create(out var state, out var sets);
        var endpoint = adapter.Endpoint;
        var point = IPEndPoint.Parse(endpoint);
        Assert.Equal(IPAddress.Loopback, point.Address);
        Assert.True(point.Port > 0);

        var cold = await AskAsync(endpoint, stream, type).ConfigureAwait(false);
        Assert.Equal(DnsMessage.ServerFailure, cold.Code);
        var awg = new RouteRule { Name = "other", Id = 1, Inbounds = ["awg1"], Action = RouteAction.Block };
        var route = Direct(upstream.Endpoint) with { Inbounds = [First], Targets = ["domain:example.test"] };
        var plan = Plan([awg, route]);
        adapter.Publish(endpoint, plan, Clients);

        var first = await AskAsync(endpoint, stream, type).ConfigureAwait(false);
        var second = await AskAsync(endpoint, stream, type, id: 8).ConfigureAwait(false);
        Address(first, expected);
        Address(second, expected);
        Assert.Equal((ushort)8, second.Id);
        Assert.Equal(stream, upstream.Stream);
        Assert.Equal(1, upstream.Calls);
        Assert.Equal(1L, state.Cached);
        Assert.Equal(0, sets.Waiting);
        Assert.False(state.IsRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestrictedNamesCannotFallThroughToBroaderPolicies(bool byClient)
    {
        using var restricted = new Witness();
        using var fallback = new Witness();
        using var adapter = Create(out _, out _);
        var endpoint = adapter.Endpoint;
        var rule = Direct(restricted.Endpoint) with
        {
            Targets = ["domain:example.test"],
            Clients = byClient ? [Client] : [],
            Inbounds = byClient ? [] : [First],
        };
        var other = Direct(fallback.Endpoint) with { Id = 3, Position = 3 };
        var plan = Plan([rule, other], [First, Second]);
        var ambiguous = XrayDnsAdapter.IsAmbiguous(rule, plan.Inbound, Clients);
        Assert.True(ambiguous);
        adapter.Publish(endpoint, plan, Clients);
        var denied = await AskAsync(endpoint).ConfigureAwait(false);
        Assert.Equal(DnsMessage.ServerFailure, denied.Code);
        Assert.Equal(0, restricted.Calls);
        Assert.Equal(0, fallback.Calls);

        var unrelated = await AskAsync(endpoint, name: "other.test").ConfigureAwait(false);
        Address(unrelated, "192.0.2.1");
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task AllActiveInboundsCanShareAResolverAndSkipCanSelectTheNextPolicy()
    {
        using var skipped = new Witness();
        using var upstream = new Witness();
        using var adapter = Create(out _, out _);
        var endpoint = adapter.Endpoint;
        var skip = new TrafficRule { Id = 1, Name = "skip", DnsMode = TrafficDnsMode.Skip };
        var first = Direct(skipped.Endpoint) with { Clients = [Client], Criteria = [skip] };
        var other = Direct(upstream.Endpoint) with { Id = 3, Position = 3, Inbounds = [First, Second, "awg1"] };
        var plan = Plan([first, other], [First, Second]);
        var ambiguous = XrayDnsAdapter.IsAmbiguous(first, plan.Inbound, Clients);
        Assert.False(ambiguous);
        adapter.Publish(endpoint, plan, Clients);
        var answer = await AskAsync(endpoint).ConfigureAwait(false);
        Address(answer, "192.0.2.1");
        Assert.Equal(1, upstream.Calls);
        Assert.Equal(0, skipped.Calls);
    }

    [Theory]
    [InlineData("member")]
    [InlineData("group")]
    [InlineData("outbound")]
    [InlineData("system")]
    public async Task BalancerPoliciesRetainTheirDnsSource(string source)
    {
        using var upstream = new Witness();
        using var other = new Witness();
        using var adapter = Create(out _, out _);
        var endpoint = adapter.Endpoint;
        var mode = source switch
        {
            "system" => TrafficDnsMode.System,
            "member" => TrafficDnsMode.Custom,
            _ => TrafficDnsMode.Default,
        };
        var criterion = new TrafficRule
        {
            Id = 55,
            Name = "names",
            DnsMode = mode,
            Dns = [other.Endpoint],
            DnsMembers = new Dictionary<string, IReadOnlyList<string>> { ["local"] = [upstream.Endpoint] },
        };
        var rule = new RouteRule { Name = "one", Outbound = "mix", Criteria = [criterion] };
        var local = new OutboundConfig
        {
            Name = "local",
            Dns = source == "outbound" ? [upstream.Endpoint] : [other.Endpoint],
        };
        var group = new Balancer
        {
            Name = "mix",
            Members = ["local"],
            Dns = source == "outbound" ? [] : source == "group" ? [upstream.Endpoint] : [other.Endpoint],
        };
        var plan = Plan([rule], outbound: local, group: group) with
        {
            HostDns = source == "system" ? [upstream.Endpoint] : [other.Endpoint],
        };
        adapter.Publish(endpoint, plan, Clients);

        var answer = await AskAsync(endpoint).ConfigureAwait(false);
        Address(answer, "192.0.2.1");
        Assert.Equal(1, upstream.Calls);
        Assert.Equal(0, other.Calls);
    }

    [Fact]
    public async Task DnsOnlyChangesKeepThePortAndIsolateCachedAnswers()
    {
        using var first = new Witness();
        using var second = new Witness("192.0.2.2");
        using var adapter = Create(out _, out _);
        var endpoint = adapter.Endpoint;
        var old = Direct(first.Endpoint);
        var current = Direct(second.Endpoint);
        var original = Plan([old]);
        var next = Plan([current]);
        adapter.Publish(endpoint, original, Clients);

        var failure = Assert.Throws<XrayFailure>(() => adapter.Publish("127.0.0.1:0", next, Clients));
        Assert.Equal("resolver-unavailable", failure.Code);
        var initial = await AskAsync(endpoint).ConfigureAwait(false);
        Address(initial, "192.0.2.1");
        adapter.Publish(endpoint, next, Clients);
        Assert.Equal(endpoint, adapter.Endpoint);
        var changed = await AskAsync(endpoint).ConfigureAwait(false);
        Address(changed, "192.0.2.2");
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);

        adapter.Publish(null, null, Clients);
        var fresh = adapter.Endpoint;
        var cold = await AskAsync(fresh).ConfigureAwait(false);
        Assert.Equal(DnsMessage.ServerFailure, cold.Code);
    }

    [Theory]
    [InlineData("0.0.0.0", DnsMessage.ServerFailure, 0)]
    [InlineData("::", 0, 1)]
    public async Task WildcardListenersProtectOnlyTheirAddressFamily(
        string wildcard,
        int code,
        int requests)
    {
        using var upstream = new Witness();
        using var adapter = Create(out _, out _);
        var endpoint = adapter.Endpoint;
        var point = IPEndPoint.Parse(upstream.Endpoint);
        var rule = Direct(upstream.Endpoint);
        var settings = DnsDefaults.Fresh with { Port = point.Port, Listen = [wildcard] };
        var plan = Plan([rule]) with { Dns = settings };
        adapter.Publish(endpoint, plan, Clients);
        var answer = await AskAsync(endpoint).ConfigureAwait(false);
        Assert.Equal(code, answer.Code);
        Assert.Equal(requests, upstream.Calls);
    }

    [Theory]
    [InlineData("self")]
    [InlineData("mapped")]
    [InlineData("active")]
    [InlineData("configured")]
    public async Task ARecursiveUpstreamRejectsTheWholeListBeforeQueryingIt(string kind)
    {
        using var upstream = new Witness();
        using var adapter = Create(out var state, out _);
        var endpoint = adapter.Endpoint;
        var point = IPEndPoint.Parse(endpoint);
        using var listener = new Witness();
        var listening = IPEndPoint.Parse(listener.Endpoint);
        var recursive = kind switch
        {
            "mapped" => $"[::ffff:127.0.0.1]:{point.Port}",
            "active" or "configured" => listener.Endpoint,
            _ => endpoint,
        };
        var rule = Direct(upstream.Endpoint) with { Dns = [upstream.Endpoint, recursive] };
        var plan = Plan([rule]);
        if (kind == "active")
        {
            var settings = plan.Dns with { Port = listening.Port };
            state.Took(settings);
            var listeners = new[] { "127.0.0.1" };
            state.Started(listeners, DateTimeOffset.UtcNow);
        }
        if (kind == "configured")
        {
            plan = plan with { Dns = plan.Dns with { Listen = ["127.0.0.1"], Port = listening.Port } };
        }
        adapter.Publish(endpoint, plan, Clients);

        var rejected = await AskAsync(endpoint).ConfigureAwait(false);
        Assert.Equal(DnsMessage.ServerFailure, rejected.Code);
        Assert.Equal(1L, state.Questions);
        Assert.Equal(0, listener.Calls);
        Assert.Equal(0, upstream.Calls);
    }

    private static RouteRule Direct(string server) => new()
    {
        Id = 2,
        Position = 2,
        Name = "direct",
        Action = RouteAction.Direct,
        Dns = [server],
    };

    private static RoutePlan Plan(
        IReadOnlyList<RouteRule> rules,
        IReadOnlyList<string>? inbounds = null,
        OutboundConfig? outbound = null,
        Balancer? group = null)
    {
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var entries = inbounds ?? [First];
        var outbounds = outbound is null ? Array.Empty<OutboundConfig>() : new[] { outbound };
        var groups = group is null ? Array.Empty<Balancer>() : new[] { group };
        return RoutePlan.Build(rules, outbounds, index, entries, DnsDefaults.Fresh, groups, clientSelectors: Clients);
    }

    private static XrayDnsAdapter Create(out DnsState state, out DnsSets sets)
    {
        var ledger = new Ledger();
        sets = new DnsSets(ledger);
        state = new DnsState();
        return new XrayDnsAdapter(sets, state, TimeProvider.System, NullLogger<XrayDnsAdapter>.Instance);
    }

    private static async Task<DnsMessage> AskAsync(
        string endpoint,
        bool stream = false,
        DnsRecordType type = DnsRecordType.A,
        string name = Name,
        ushort id = 7)
    {
        var timeout = TimeSpan.FromSeconds(4);
        var servers = new[] { endpoint };
        using var client = new DnsUpstream(servers, timeout);
        var request = DnsBuilder.Question(id, name, type);
        var response = await client.AskAsync(request, stream, CancellationToken.None).ConfigureAwait(false);
        Assert.NotNull(response);
        var message = DnsMessage.Read(response);
        Assert.NotNull(message);
        return message;
    }

    private static void Address(DnsMessage response, string expected)
    {
        Assert.Equal(0, response.Code);
        var address = Assert.Single(response.Addresses);
        var value = address.ToString();
        Assert.Equal(expected, value);
    }

    private sealed class Witness : IDisposable
    {
        private readonly DnsServer _server;
        private readonly string _address;
        private int _calls;

        /// <summary>
        /// ctor
        /// </summary>
        public Witness(string address = "192.0.2.1")
        {
            _address = address;
            _server = new DnsServer(RespondAsync);
            var addresses = new[] { IPAddress.Loopback };
            _server.Start(addresses, 0);
            Endpoint = $"127.0.0.1:{_server.Port}";
        }

        public string Endpoint { get; }

        public int Calls => Volatile.Read(ref _calls);

        public bool Stream { get; private set; }

        public void Dispose() => _server.Stop();

        private Task<byte[]?> RespondAsync(
            ReadOnlyMemory<byte> packet,
            bool stream,
            IPAddress? from,
            CancellationToken ct)
        {
            var request = DnsMessage.Read(packet.Span);
            if (request is null)
            {
                return Task.FromResult<byte[]?>(null);
            }

            Stream = stream;
            Interlocked.Increment(ref _calls);
            var address = request.Type == DnsRecordType.A ? _address : "2001:db8::1";
            var record = new Told(request.Question, request.Type, 300, address);
            var answer = DnsBuilder.Answer(request.Id, request.Question, request.Type, record);
            return Task.FromResult<byte[]?>(answer);
        }
    }
}
