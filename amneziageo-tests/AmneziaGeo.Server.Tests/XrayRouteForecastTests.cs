using System.Net;
using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayRouteForecastTests
{
    [Theory]
    [InlineData(BalanceStrategy.Priority, true, true, "priority", "east")]
    [InlineData(BalanceStrategy.Priority, false, true, "only", "west")]
    [InlineData(BalanceStrategy.Best, true, true, "best", "west")]
    [InlineData(BalanceStrategy.Random, true, true, "random", "east")]
    [InlineData(BalanceStrategy.Random, false, false, "no-live-member", "")]
    public void SeparatesTheProbeFromEligibleMembers(
        string strategy,
        bool eastLive,
        bool westLive,
        string reason,
        string selected)
    {
        var id = Guid.NewGuid();
        var key = XrayRouteBuilder.Selector(id);
        var inbound = new XrayRouteInbound(id, "Home", "home");
        var east = new OutboundConfig { Name = "east", Kind = OutboundKind.Wg, Mark = 0xa601, Probe = "test" };
        var west = east with { Name = "west", Kind = OutboundKind.Xray, Mark = 0xa602, XrayCredential = "secret" };
        var excluded = west with { Name = "revoked", Mark = 0xa603, XrayAllowed = false };
        var group = new Balancer { Name = "group", Strategy = strategy, Members = ["east", "west", "revoked"] };
        var delays = new Dictionary<string, double> { ["east"] = 20, ["west"] = 10, ["revoked"] = 1 };
        var rule = new RouteRule { Id = 7, Name = "Site", Targets = ["203.0.113.0/24"], Outbound = "group" };
        var live = new HashSet<string> { "revoked" };
        if (eastLive)
        {
            live.Add("east");
        }
        if (westLive)
        {
            live.Add("west");
        }

        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var plan = RoutePlan.Build([rule], [east, west, excluded], index, [key],
            balancers: [group], alive: live, latencies: delays);
        var query = new XrayRouteQuestion("home", "203.0.113.42", true, 443, "tcp", "");
        var tag = selected switch
        {
            "east" => XrayRouteBuilder.MarkTag(east.Mark),
            "west" => XrayRouteBuilder.MarkTag(west.Mark),
            _ => XrayRouteBuilder.Held,
        };
        var reply = new XrayRouteResult(true, tag, []);
        var result = XrayRouteForecast.Describe(plan, inbound, null, query, reply, "AsIs", false, "applied");
        Assert.Equal(selected, result.Selected);
        Assert.Equal("Site", result.Forecast.Rule?.Name);
        var exit = result.Forecast.Exit;
        Assert.NotNull(exit);
        Assert.Equal("group", exit.Name);
        Assert.Equal(reason, exit.Selection);
        Assert.True(exit.Members[2].Excluded);
        Assert.False(exit.Members[2].IsPicked);
        if (selected.Length == 0)
        {
            Assert.Equal(RouteProbe.Held, result.Verdict);
            Assert.Equal(RouteProbe.Held, result.Forecast.Verdict);
        }
        else
        {
            var picked = exit.Members.Where(member => member.IsPicked).Select(member => member.Name).ToArray();
            Assert.Contains(selected, picked);
            var expected = strategy == BalanceStrategy.Random ? 2 : 1;
            Assert.Equal(expected, picked.Length);
        }
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("secret", json);
    }

    [Fact]
    public void UsesTheClientAndSourcePortWithoutExposingTheCredentialOrForeignTags()
    {
        var id = Guid.NewGuid();
        var user = Guid.NewGuid();
        var inbound = new XrayRouteInbound(id, "Home", "home");
        var client = new XrayRouteUser(user, "Phone", "secret@example.test", [id]);
        var rule = new RouteRule { Id = 8, Name = "Scope", Action = RouteAction.Block, Targets = ["example.test"],
            Clients = [XrayRouteBuilder.Selector(user)], Inbounds = [XrayRouteBuilder.Selector(id)],
            SourcePorts = ["10000-20000"], Ports = ["443"], Protocol = RouteProtocol.Udp };
        var plan = Plan(inbound, client, [rule]);
        var question = new XrayRouteQuestion("home", "www.example.test", false, 443, "udp", client.Email, 10000);
        var reply = new XrayRouteResult(true, "secret-tag", ["secret-group"]);
        var result = XrayRouteForecast.Describe(plan, inbound, client, question, reply, "AsIs", false, "failed");
        Assert.Equal("Phone", result.Client);
        Assert.Equal("failed", result.SyncState);
        Assert.Equal(RouteProbe.Out, result.Verdict);
        Assert.Equal(RouteProbe.Block, result.Forecast.Verdict);
        Assert.Equal("Scope", result.Forecast.Rule?.Name);
        Assert.Empty(result.Selected);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("secret", json);

        var missed = question with { SourcePort = 9999 };
        var other = XrayRouteForecast.Describe(plan, inbound, client, missed, reply, "AsIs", false, "pending");
        var port = Assert.Single(other.Forecast.Steps);
        Assert.Equal("source-port", port.Reason);
        Assert.Null(other.Forecast.Rule);
        var anonymous = XrayRouteForecast.Describe(plan, inbound, null, question, reply, "AsIs", false, "disabled");
        var source = Assert.Single(anonymous.Forecast.Steps);
        Assert.Equal("source", source.Reason);
        Assert.Null(anonymous.Forecast.Rule);
    }

    [Fact]
    public void RespectsDnsInterceptionAndResolvesIpConditionsInTheConfiguredOrder()
    {
        var id = Guid.NewGuid();
        var user = Guid.NewGuid();
        var inbound = new XrayRouteInbound(id, "Home", "home");
        var client = new XrayRouteUser(user, "Phone", "phone@example.test", [id]);
        var torrent = new RouteRule { Id = 1, Name = "P2P", Protocol = RouteProtocol.BitTorrent, Action = RouteAction.Block };
        var ip = new RouteRule { Id = 2, Name = "IP", Targets = ["2001:db8::/32"], Action = RouteAction.Block };
        var domain = new RouteRule { Id = 3, Name = "Domain", Targets = ["example.test"], Action = RouteAction.Direct };
        var plan = Plan(inbound, client, [torrent, ip, domain]);
        var question = new XrayRouteQuestion("home", "example.test", false, 443, "tcp", client.Email);
        var address = IPAddress.Parse("2001:db8::42");
        var reply = new XrayRouteResult(true, XrayRouteBuilder.Block, []) { Addresses = [address] };
        var first = XrayRouteForecast.Describe(plan, inbound, client, question, reply, "IPOnDemand", true, "applied");
        Assert.Equal("IP", first.Forecast.Rule?.Name);
        Assert.Equal("sniffed-protocol", first.Forecast.Steps[0].Reason);
        Assert.Equal("panel", first.Forecast.Resolver);
        Assert.Equal(["2001:db8::42"], first.Forecast.Addresses);
        var fallback = XrayRouteForecast.Describe(plan, inbound, client, question, reply, "IPIfNonMatch", false, "pending");
        Assert.Equal("Domain", fallback.Forecast.Rule?.Name);
        Assert.Equal("xray", fallback.Forecast.Resolver);

        var dns = question with { Port = 53, Network = "udp" };
        var resolver = new XrayRouteResult(true, XrayRouteBuilder.Dns, []);
        var answer = XrayRouteForecast.Describe(plan, inbound, client, dns, resolver, "AsIs", true, "applied");
        Assert.Equal(RouteProbe.Resolver, answer.Verdict);
        Assert.Equal(RouteProbe.Resolver, answer.Forecast.Verdict);
        Assert.Null(answer.Forecast.Rule);
        Assert.Empty(answer.Forecast.Steps);
    }

    private static RoutePlan Plan(
        XrayRouteInbound inbound,
        XrayRouteUser client,
        RouteRule[] rules)
    {
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var key = XrayRouteBuilder.Selector(inbound.Id);
        var selector = XrayRouteBuilder.Selector(client.Id);
        var clients = new HashSet<string> { selector };
        return RoutePlan.Build(rules, [], index, [key], clientSelectors: clients);
    }
}
