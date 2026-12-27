using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayRoutingTests
{
    [Fact]
    public void MixedRuleInstallsOnlyLinuxInterfacesInTheKernel()
    {
        var id = Guid.NewGuid();
        var xray = XrayRouteBuilder.Selector(id);
        var mixed = new RouteRule
        {
            Id = 13, Name = "Mixed", Action = RouteAction.Block, Inbounds = [xray, "awg0"], Ports = ["18083"]
        };
        var xrayOnly = new RouteRule { Id = 14, Name = "Xray", Action = RouteAction.Block, Inbounds = [xray] };
        var index = Index();
        var plan = RoutePlan.Build([mixed, xrayOnly], [], index, ["awg0"]);
        var installed = RouteRuleset.Text(plan);
        Assert.Contains("iifname { \"awg0\" }", installed);
        Assert.Contains("18083", installed);
        Assert.DoesNotContain(xray, installed);
        Assert.False(plan.Legs[1].IsOnHost);
    }

    [Fact]
    public void ScopesMixedTargetRulesAndPreservesThreeXuiRoutes()
    {
        var first = new XrayRouteInbound(Guid.NewGuid(), "First", "first");
        var second = new XrayRouteInbound(Guid.NewGuid(), "Second", "second");
        var firstSelector = XrayRouteBuilder.Selector(first.Id);
        var secondSelector = XrayRouteBuilder.Selector(second.Id);
        var client = new XrayRouteUser(Guid.NewGuid(), "Client", "a+qa@example.test", [first.Id]);
        var clientSelector = XrayRouteBuilder.Selector(client.Id);
        var blocked = new RouteRule
        {
            Id = 15, Name = "Block", Action = RouteAction.Block, Position = 0,
            Targets = ["example.test", "203.0.113.0/24", "2001:db8::/32"],
            Inbounds = [firstSelector, secondSelector], Clients = [clientSelector], Protocol = RouteProtocol.Udp,
            Ports = ["443"], SourcePorts = ["10000-20000"]
        };
        var awg = new RouteRule { Id = 16, Name = "AWG", Action = RouteAction.Block, Inbounds = ["awg0"] };
        var index = Index();
        var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { clientSelector };
        var plan = RoutePlan.Build([blocked, awg], [], index, [firstSelector, secondSelector], clientSelectors: clients);
        var before = Template();
        var result = XrayRouteBuilder.Build(before, plan, [first, second], [client], true, "127.0.0.1:5353", true);
        Assert.Empty(result.Issues);
        var rules = result.Template["routing"]!["rules"]!.AsArray();
        Assert.Equal("api", (string?)rules[0]!["outboundTag"]);
        Assert.Equal("local-policy", (string?)rules[^1]!["ruleTag"]);
        var managed = rules.Where(rule => XrayRouteBuilder.Property(rule, "ruleTag").Contains("-rule-15-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, managed.Length);
        var domain = managed[0]!;
        var address = managed[1]!;
        Assert.Equal("first", (string?)domain["inboundTag"]![0]);
        Assert.Equal("regexp:(?i)^a\\+qa@example\\.test$", (string?)domain["user"]![0]);
        Assert.Equal("udp", (string?)address["network"]);
        Assert.Equal("10000-20000", (string?)address["sourcePort"]);
        Assert.Equal("domain:example.test", (string?)domain["domain"]![0]);
        Assert.Equal("203.0.113.0/24", (string?)address["ip"]![0]);
        Assert.Equal("2001:db8::/32", (string?)address["ip"]![1]);
        Assert.Equal("foreign", (string?)result.Template["outbounds"]![0]!["tag"]);

        var applied = XrayRouteBuilder.Build(result.Template, plan, [first, second], [client], true, "127.0.0.1:5353", true);
        Assert.True(JsonNode.DeepEquals(result.Template, applied.Template));
        var withdrawn = XrayRouteBuilder.Build(applied.Template, plan, [], [], true, null, false);
        Assert.True(JsonNode.DeepEquals(before, withdrawn.Template));
    }

    [Fact]
    public void UsesCurrentBalancingSelectionAndHoldsWhenExitsAreDown()
    {
        var inbound = new XrayRouteInbound(Guid.NewGuid(), "First", "first");
        var key = XrayRouteBuilder.Selector(inbound.Id);
        var rule = new RouteRule { Id = 7, Name = "Through group", Outbound = "group" };
        var first = new OutboundConfig { Id = 3, Name = "first", Mark = 0xa603, Probe = "test" };
        var second = new OutboundConfig { Id = 5, Name = "second", Mark = 0xa605, Probe = "test" };
        var group = new Balancer { Name = "group", Strategy = BalanceStrategy.Random, Members = ["first", "second"] };
        var live = new HashSet<string>(StringComparer.Ordinal) { "first", "second" };
        var latencies = new Dictionary<string, double> { ["first"] = 20, ["second"] = 10 };
        var before = Template();

        var random = Build(group, live);
        var balancers = random.Template["routing"]!["balancers"]!.AsArray();
        var native = Assert.Single(balancers)!;
        Assert.Equal("random", (string?)native["strategy"]!["type"]);
        Assert.Equal(2, native["selector"]!.AsArray().Count);
        Assert.Equal("amneziageo-routing-observer", (string?)random.Template["observatory"]!["subjectSelector"]![0]);
        AssertMark(random, 0xa603);
        AssertMark(random, 0xa605);

        var firstTag = XrayRouteBuilder.MarkTag(first.Mark);
        var secondTag = XrayRouteBuilder.MarkTag(second.Mark);
        var priorityGroup = group with { Strategy = BalanceStrategy.Priority };
        var bestGroup = group with { Strategy = BalanceStrategy.Best };
        AssertChoice(priorityGroup, firstTag);
        AssertChoice(bestGroup, secondTag);
        live.Remove("first");
        AssertChoice(priorityGroup, secondTag);
        AssertChoice(group, secondTag);
        live.Clear();
        AssertChoice(group, XrayRouteBuilder.Held);
        AssertChoice(priorityGroup, XrayRouteBuilder.Held);
        AssertChoice(bestGroup, XrayRouteBuilder.Held);
        live.Add("first");
        AssertChoice(bestGroup, firstTag);
        live.Add("second");
        var restored = Build(group, live);
        var same = JsonNode.DeepEquals(random.Template, restored.Template);
        Assert.True(same);

        void AssertChoice(Balancer balancer, string expected)
        {
            var change = Build(balancer, live);
            var template = change.Template;
            var samePaths = JsonNode.DeepEquals(random.Template["outbounds"], template["outbounds"]);
            var sameObserver = JsonNode.DeepEquals(random.Template["observatory"], template["observatory"]);
            var groups = template["routing"]!["balancers"]!.AsArray();
            var target = (string?)template["routing"]!["rules"]![2]!["outboundTag"];
            Assert.True(samePaths);
            Assert.True(sameObserver);
            Assert.Empty(groups);
            Assert.Equal(expected, target);
        }

        XrayRouteChange Build(Balancer balancer, HashSet<string> alive)
        {
            var index = Index();
            var plan = RoutePlan.Build([rule], [first, second], index, [key], balancers: [balancer], alive: alive, latencies: latencies);
            return XrayRouteBuilder.Build(before, plan, [inbound], [], true, null, true);
        }
    }

    [Fact]
    public void RemoteCoreRequiresAnExistingOutboundInsteadOfALocalSocketMark()
    {
        var inbound = new XrayRouteInbound(Guid.NewGuid(), "First", "first");
        var selector = XrayRouteBuilder.Selector(inbound.Id);
        var rule = new RouteRule { Id = 19, Name = "Through path", Outbound = "first" };
        var exit = new OutboundConfig { Id = 3, Name = "first", Mark = 0xa603 };
        var index = Index();
        var plan = RoutePlan.Build([rule], [exit], index, [selector]);
        var current = Template();
        var absent = XrayRouteBuilder.Build(current, plan, [inbound], [], false, null, true);
        var issue = Assert.Single(absent.Issues);
        Assert.True(issue.Blocking);
        Assert.Equal("remote-outbound", issue.Code);

        var tag = XrayRouteBuilder.LinkedTag(exit.Id);
        current["outbounds"]!.AsArray().Add(new JsonObject { ["tag"] = tag, ["protocol"] = "freedom" });
        var result = XrayRouteBuilder.Build(current, plan, [inbound], [], false, null, true);
        Assert.Empty(result.Issues);
        Assert.Equal(tag, (string?)result.Template["routing"]!["rules"]![2]!["outboundTag"]);
        Assert.Equal(3, result.Template["outbounds"]!.AsArray().Count);
    }

    private static void AssertMark(XrayRouteChange result, uint mark)
    {
        var tag = XrayRouteBuilder.MarkTag(mark);
        var outbounds = result.Template["outbounds"]!.AsArray();
        var member = Assert.Single(outbounds, one => XrayRouteBuilder.Property(one, "tag") == tag);
        Assert.Equal(mark, (uint?)member!["streamSettings"]!["sockopt"]!["mark"]);
    }

    private static GeoIndex Index()
    {
        var files = new MemoryGeoFiles();
        return GeoIndex.Load([], files);
    }

    private static JsonObject Template() => JsonNode.Parse(
        """
        {"routing":{"domainStrategy":"IPOnDemand","rules":[
          {"inboundTag":["api"],"outboundTag":"api"},
          {"inboundTag":["foreign"],"ruleTag":"local-policy","outboundTag":"foreign"}],
          "balancers":[]},"outbounds":[{"tag":"foreign","protocol":"freedom"}]}
        """)!.AsObject();
}
