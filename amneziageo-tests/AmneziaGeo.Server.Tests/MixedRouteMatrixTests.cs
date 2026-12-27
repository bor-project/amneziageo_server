using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Tests;

public sealed class MixedRouteMatrixTests
{
    private const string Awg = "awg0";

    [Theory]
    [InlineData(OutboundKind.Xray, BalanceStrategy.Priority)]
    [InlineData(OutboundKind.Xray, BalanceStrategy.Best)]
    [InlineData(OutboundKind.Xray, BalanceStrategy.Random)]
    [InlineData(OutboundKind.Wg, BalanceStrategy.Priority)]
    [InlineData(OutboundKind.Wg, BalanceStrategy.Best)]
    [InlineData(OutboundKind.Wg, BalanceStrategy.Random)]
    [InlineData(OutboundKind.Local, BalanceStrategy.Priority)]
    [InlineData(OutboundKind.Local, BalanceStrategy.Best)]
    [InlineData(OutboundKind.Local, BalanceStrategy.Random)]
    [InlineData("", BalanceStrategy.Priority)]
    [InlineData("", BalanceStrategy.Best)]
    [InlineData("", BalanceStrategy.Random)]
    [InlineData("", "")]
    public void BothInboundAdaptersFollowTheSameHealthyExits(string partnerKind, string strategy)
    {
        var direct = OutboundDefaults.Direct() with { Id = 1 };
        var first = new OutboundConfig
        {
            Id = 2, Name = "xray1", Kind = OutboundKind.Xray, Mark = 0xa602, Probe = direct.Probe,
        };
        var partner = partnerKind == OutboundKind.Local
            ? direct
            : new OutboundConfig { Id = 3, Name = "backup", Kind = partnerKind, Mark = 0xa603, Probe = direct.Probe };
        var paired = partnerKind.Length > 0;
        var exits = new List<OutboundConfig> { direct, first };
        if (paired && partnerKind != OutboundKind.Local)
        {
            exits.Add(partner);
        }

        var groups = new List<Balancer>();
        if (strategy.Length > 0)
        {
            var group = new Balancer
            {
                Id = 11, Name = "pool", Strategy = strategy,
                Members = paired ? [first.Name, partner.Name] : [first.Name],
            };
            groups.Add(group);
        }

        var id = Guid.NewGuid();
        var inbound = new XrayRouteInbound(id, "Xray", "xray-in");
        var selector = XrayRouteBuilder.Selector(id);
        var rule = new RouteRule
        {
            Id = 12, Name = "Mixed", Inbounds = [Awg, selector], Protocol = RouteProtocol.Tcp, Ports = ["18083"],
            Outbound = groups.Count == 0 ? first.Name : groups[0].Name,
        };
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var selectors = new HashSet<string>(StringComparer.Ordinal);
        var latencies = new Dictionary<string, double> { [first.Name] = 45, [partner.Name] = 8 };
        var paths = new Dictionary<string, OutboundState>();
        var template = JsonNode.Parse(
            """{"outbounds":[{"tag":"other","protocol":"blackhole"}],"routing":{"rules":[],"balancers":[]}}"""
        )!.AsObject();

        var both = paired ? new[] { first.Name, partner.Name } : new[] { first.Name };
        var expected = (paired, strategy) switch
        {
            (true, BalanceStrategy.Random) => new[] { first.Mark, partner.Mark },
            (true, BalanceStrategy.Best) => new[] { partner.Mark },
            _ => new[] { first.Mark },
        };

        Check(both, expected);
        var initial = template;
        if (paired)
        {
            var remaining = strategy == BalanceStrategy.Best ? first : partner;
            Check([remaining.Name], [remaining.Mark]);
        }
        Check([], []);
        if (partnerKind == OutboundKind.Wg)
        {
            var installed = new OutboundState(partner.Name, true, "", null, 0, 0, false, "");
            paths.Add(partner.Name, installed);
            Check([], [partner.Mark]);
            paths.Clear();
            Check([], []);
        }
        Check(both, expected);
        var restored = JsonNode.DeepEquals(initial, template);
        Assert.True(restored);

        void Check(string[] available, uint[] marks)
        {
            var alive = available.ToHashSet(StringComparer.Ordinal);
            if (partnerKind != OutboundKind.Local)
            {
                alive.Add(direct.Name);
            }

            var kernel = RoutePlan.Build([rule], exits, index, [Awg], balancers: groups,
                alive: alive, latencies: latencies, paths: paths);
            var core = RoutePlan.Build([rule], exits, index, [selector], balancers: groups,
                alive: alive, latencies: latencies, paths: paths, clientSelectors: selectors);
            var query = new RouteQuery { Inbound = Awg, Port = 18083 };
            var viaAwg = RouteProbe.Test(kernel, query, static (_, _) => false);
            var viaXray = query with { Inbound = selector };
            var forecast = RouteProbe.TestClient(core, viaXray, string.Empty);
            AssertDecision(viaAwg, rule.Id, marks);
            AssertDecision(forecast, rule.Id, marks);
            AssertKernel(kernel, selector, marks);

            var change = XrayRouteBuilder.Build(template, core, [inbound], [], true, null, true);
            Assert.Empty(change.Issues);
            template = change.Template;
            AssertCore(template, inbound.Tag, marks);
            if (partnerKind != OutboundKind.Local)
            {
                var forbidden = XrayRouteBuilder.MarkTag(direct.Mark);
                var outbounds = template["outbounds"]!.AsArray();
                Assert.DoesNotContain(outbounds, item => XrayRouteBuilder.Property(item, "tag") == forbidden);
            }
        }
    }

    private static void AssertDecision(RouteVerdict result, long id, uint[] marks)
    {
        var expected = marks.Length == 0 ? RouteProbe.Held : RouteProbe.Out;
        Assert.Equal(expected, result.Verdict);
        Assert.NotNull(result.Leg);
        Assert.Equal(id, result.Leg.Rule.Id);
        Assert.Equal(marks, result.Leg.Exit.Marks);
    }

    private static void AssertKernel(RoutePlan plan, string selector, uint[] marks)
    {
        var text = RouteRuleset.Text(plan);
        Assert.DoesNotContain(selector, text);
        var lines = text.Split('\n', StringSplitOptions.TrimEntries);
        var line = Assert.Single(lines, item => item.Contains("dport { 18083 }", StringComparison.Ordinal));
        var action = marks.Length switch
        {
            0 => "drop",
            1 => $"meta mark set 0x{marks[0]:x} return",
            _ => $"meta mark set numgen random mod 2 map {{ 0 : 0x{marks[0]:x}, 1 : 0x{marks[1]:x} }} return",
        };
        var expected = "iifname { \"awg0\" } tcp dport { 18083 } " + action;
        Assert.Equal(expected, line);
    }

    private static void AssertCore(JsonObject template, string inbound, uint[] marks)
    {
        var rules = template["routing"]!["rules"]!.AsArray();
        var groups = template["routing"]!["balancers"]!.AsArray();
        var outbounds = template["outbounds"]!.AsArray();
        Assert.DoesNotContain(outbounds, item => XrayRouteBuilder.Property(item, "tag") == XrayRouteBuilder.Direct);
        var rule = Assert.Single(rules, item => XrayRouteBuilder.Property(item, "port") == "18083");
        Assert.NotNull(rule);
        var inbounds = rule["inboundTag"]!.AsArray();
        var selected = Assert.Single(inbounds);
        var incoming = (string?)selected;
        Assert.Equal(inbound, incoming);
        var tags = marks.Select(XrayRouteBuilder.MarkTag).ToArray();
        if (tags.Length > 1)
        {
            var group = Assert.Single(groups);
            Assert.NotNull(group);
            var name = (string?)group["tag"];
            var choice = (string?)rule["balancerTag"];
            var strategy = (string?)group["strategy"]!["type"];
            var fallback = (string?)group["fallbackTag"];
            var members = group["selector"]!.AsArray().Select(item => (string?)item).ToArray();
            Assert.NotNull(name);
            Assert.Equal(name, choice);
            Assert.Null(rule["outboundTag"]);
            Assert.Equal("random", strategy);
            Assert.Equal(XrayRouteBuilder.Held, fallback);
            Assert.Equal(tags, members);
        }
        else
        {
            Assert.Empty(groups);
            Assert.Null(rule["balancerTag"]);
            var expected = tags.Length == 0 ? XrayRouteBuilder.Held : tags[0];
            var target = (string?)rule["outboundTag"];
            Assert.Equal(expected, target);
        }

        var held = Assert.Single(outbounds, item => XrayRouteBuilder.Property(item, "tag") == XrayRouteBuilder.Held);
        var action = (string?)held!["settings"]!["firewall"]![0]!["action"];
        Assert.Equal("block", action);
        foreach (var mark in marks)
        {
            var tag = XrayRouteBuilder.MarkTag(mark);
            var outbound = Assert.Single(outbounds, item => XrayRouteBuilder.Property(item, "tag") == tag);
            var actual = (uint?)outbound!["streamSettings"]!["sockopt"]!["mark"];
            Assert.Equal(mark, actual);
        }
    }
}
