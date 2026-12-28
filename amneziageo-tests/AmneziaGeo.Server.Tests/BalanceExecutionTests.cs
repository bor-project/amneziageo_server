using System.Net;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Balancers;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Names;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class BalanceExecutionTests
{
    private static readonly OutboundConfig[] Inventory =
    [
        new() { Name = "east", Kind = OutboundKind.Wg, Mark = 0xa601 },
        new() { Name = "west", Kind = OutboundKind.Xray, Mark = 0xa602 },
        new() { Name = "north", Kind = OutboundKind.Local, Mark = 0xa603 },
    ];

    private static readonly Balancer Group = new() { Id = 13, Name = "pool", Members = ["west", "east", "north"] };

    [Fact]
    public void StickySurvivorsKeepTheirSlotsAcrossFailureAndRecovery()
    {
        var group = Group with { Strategy = BalanceStrategy.ClientAffinity };
        var plan = Plan(group);
        var live = new HashSet<string> { "west", "north" };
        var reduced = Plan(group, live);
        var fresh = Plan(group);
        var names = new NameMarks();
        var original = plan.Legs[0].Exit;
        var changed = reduced.Legs[0].Exit;
        var restored = fresh.Legs[0].Exit;
        Assert.Equal([0xa602u, 0xa603u, 0xa603u], changed.Distribution);
        foreach (var address in new[] { "10.0.0.4", "10.0.0.32", "fd00::4", "fd00::1b" })
        {
            var client = IPAddress.Parse(address);
            var mark = names.Pick(original, client);
            var again = names.Pick(restored, client);
            var fallback = names.Pick(changed, client);
            var expected = mark == 0xa601 ? 0xa603u : mark;
            var dns = DnsSticky.Way(group, reduced.Ways, client);
            Assert.Equal(mark, again);
            Assert.Equal(expected, fallback);
            Assert.Equal(fallback, dns.Mark);
        }
        var rules = RouteRuleset.Text(reduced);
        Assert.Contains("jhash ip saddr mod 3", rules);
        Assert.Contains("jhash ip6 saddr mod 3", rules);
    }

    [Fact]
    public void RoundRobinStartsAtTheFirstMemberForEachDecisionPoint()
    {
        var group = Group with { Strategy = BalanceStrategy.RoundRobin };
        var plan = Plan(group);
        var another = Plan(group);
        var routes = new DnsRoutes(() => plan);
        using var release = routes;
        var names = new NameMarks();
        var client = IPAddress.Loopback;
        foreach (var mark in new uint[] { 0xa602, 0xa601, 0xa603, 0xa602 })
        {
            var selected = names.Pick(plan.Legs[0].Exit, client);
            var dns = routes.Select("example.com");
            Assert.Equal(mark, selected);
            Assert.Equal(mark, dns.Way.Mark);
        }
        var first = names.Pick(another.Legs[0].Exit, client);
        Assert.Equal(0xa602u, first);
    }

    [Fact]
    public void WeightsOnlyCountAvailableMembersAndKeepMembersUnique()
    {
        var weights = new Dictionary<string, int> { ["west"] = 3, ["east"] = 7 };
        var group = Group with { Strategy = BalanceStrategy.Weighted, Weights = weights };
        var live = new HashSet<string> { "west", "north" };
        var plan = Plan(group, live);
        var leg = Assert.Single(plan.Legs);
        Assert.Equal([0xa602u, 0xa603u], leg.Exit.Marks);
        Assert.Equal([0xa602u, 0xa602u, 0xa602u, 0xa603u], leg.Exit.Distribution);
        var rules = RouteRuleset.Text(plan);
        Assert.Contains("numgen random mod 4 map { 0-2 : 0xa602, 3 : 0xa603 }", rules);
        var inbound = new XrayRouteInbound(Guid.NewGuid(), "test", "managed");
        var state = new NativeXrayState();
        var change = XrayRouteBuilder.Build(state.Template, plan, [inbound], [], true, null, true);
        Assert.Empty(change.Issues);
        var selectors = change.Template["routing"]!["balancers"]![0]!["selector"]!.AsArray();
        var tags = selectors.Select(value => value!.GetValue<string>()).ToArray();
        var unique = tags.Distinct().Count();
        var west = tags.Count(tag => XrayBalanceSlots.MatchesMark(tag, 0xa602));
        var north = tags.Count(tag => XrayBalanceSlots.MatchesMark(tag, 0xa603));
        Assert.Equal(4, unique);
        Assert.Equal(3, west);
        Assert.Equal(1, north);
    }

    [Theory]
    [InlineData(0, 0, "west", true)]
    [InlineData(2, 1, "east", true)]
    [InlineData(2, null, "west", false)]
    public void LoadAndMissingMetricsAgreeAcrossTheApiAndRoutes(int west, int? east, string selected, bool measured)
    {
        var group = Group with { Strategy = BalanceStrategy.LeastLoad, Members = ["west", "east"] };
        var states = Inventory.Select(item => new OutboundState(item.Name, true, "", null, 0, 0, true, "")
        {
            Connections = item.Name == "east" ? east : west,
        }).ToArray();
        var paths = states.ToDictionary(item => item.Name);
        var plan = Plan(group, paths: paths);
        var response = BalanceAnswers.Balancer(group, Inventory, states);
        var dns = DnsExit.Way(group.Name, plan.Ways);
        var mark = Inventory.Single(one => one.Name == selected).Mark;
        Assert.Equal(mark, plan.Legs[0].Mark);
        Assert.Equal(selected, dns.Outbound);
        Assert.Equal(selected, response.State.Preferred);
        Assert.Equal(measured, response.State.LoadAvailable);
        var rules = RouteRuleset.Text(plan);
        Assert.Contains("ct direction original ct mark 0 meta mark 0xa601-0xa6ff ct mark set meta mark", rules);
    }

    [Fact]
    public void ExpiredReadingsAreDiscardedAfterAnIncompleteDump()
    {
        var clock = new Ticks();
        var reads = 0;
        var logger = NullLogger<ConnectionLoad>.Instance;
        var load = new ConnectionLoad(clock, logger, Read);
        var first = load.Read();
        var cached = load.Read();
        Assert.Same(first, cached);
        Assert.Equal(1, reads);
        clock.Seconds = 5;
        var failed = load.Read();
        Assert.Null(failed);
        clock.Seconds = 10;
        var recovered = load.Read();
        Assert.Equal(3, recovered![0xa601]);

        IReadOnlyDictionary<uint, int> Read()
        {
            reads++;
            if (reads == 2)
            {
                throw new NetlinkException("interrupted");
            }
            return new Dictionary<uint, int> { [0xa601] = reads };
        }
    }

    [Fact]
    public void XrayAffinityUsesStableUsersAndDoesNotBroadenTheClientFilter()
    {
        var group = Group with { Strategy = BalanceStrategy.ClientAffinity };
        var inbound = new XrayRouteInbound(Guid.NewGuid(), "test", "managed");
        var user = new XrayRouteUser(Guid.NewGuid(), "one", "user+1@test", [inbound.Id]);
        var other = new XrayRouteUser(Guid.NewGuid(), "two", "other@test", [inbound.Id]);
        var selector = XrayRouteBuilder.Selector(user.Id);
        var inKey = XrayRouteBuilder.Selector(inbound.Id);
        var rule = new RouteRule { Id = 15, Name = "one", Outbound = group.Name, Clients = [selector] };
        var index = Index();
        var allowed = new HashSet<string> { selector };
        var plan = RoutePlan.Build([rule], Inventory, index, [inKey], balancers: [group], clientSelectors: allowed);
        var state = new NativeXrayState();
        var change = XrayRouteBuilder.Build(state.Template, plan, [inbound], [user, other], true, null, true);
        Assert.Empty(change.Issues);
        var rules = change.Template["routing"]!["rules"]!.AsArray();
        Assert.Equal(2, rules.Count);
        var filter = rules[1]!["user"]!.AsArray();
        var pattern = Assert.Single(filter)!.GetValue<string>();
        Assert.Contains(@"user\+1", pattern);
        var key = user.Id.ToByteArray();
        var selected = plan.Legs[0].Exit.ForClient(key);
        var expected = XrayRouteBuilder.MarkTag(selected);
        var actual = (string?)rules[1]!["outboundTag"];
        Assert.Equal(expected, actual);
    }

    private static RoutePlan Plan(
        Balancer group,
        IReadOnlySet<string>? live = null,
        IReadOnlyDictionary<string, OutboundState>? paths = null)
    {
        var rule = new RouteRule { Id = 1, Name = "choice", Outbound = group.Name, Dns = ["192.0.2.1"] };
        var index = Index();
        return RoutePlan.Build([rule], Inventory, index, ["awg0"], balancers: [group], alive: live, paths: paths);
    }

    private static GeoIndex Index()
    {
        var files = new MemoryGeoFiles();
        return GeoIndex.Load([], files);
    }

    private sealed class Ticks : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}
