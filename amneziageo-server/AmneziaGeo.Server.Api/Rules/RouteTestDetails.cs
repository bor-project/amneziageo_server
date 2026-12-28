using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Rules;

internal static class RouteTestDetails
{
    internal static RouteTestResponse Describe(
        RoutePlan plan,
        RouteQuery query,
        RouteVerdict verdict,
        string inbound,
        string resolver)
    {
        var addresses = query.Addresses.Select(item => item.ToString()).ToArray();
        var sources = query.Sources.Select(item => item.ToString()).ToArray();
        var rule = verdict.Leg is null ? null : DescribeRule(plan, verdict.Leg);
        var exit = verdict.Leg is { Rule.Action: RouteAction.Out } leg ? DescribeExit(plan.Ways, leg) : null;
        return new RouteTestResponse(verdict.Verdict, verdict.Guard, query.Name, addresses, inbound, sources,
            rule, exit, verdict.Steps) { Resolver = resolver };
    }

    private static RouteTestRule DescribeRule(RoutePlan plan, RouteLeg leg)
    {
        var row = leg.Rule;
        var place = plan.Legs.TakeWhile(item => item.Rule.Id != row.Id).Count() + 1;
        return new RouteTestRule(row.Id, row.Name, place, row.Action, row.Outbound);
    }

    private static RouteTestExit DescribeExit(RouteWays ways, RouteLeg leg)
    {
        var name = leg.Rule.Outbound.Trim();
        var group = ways.Balancer(name);
        var names = group?.Members ?? [name];
        var members = new List<RouteTestMember>();
        foreach (var member in names)
        {
            var outbound = ways.Outbound(member);
            var enabled = outbound?.IsEnabled == true;
            var excluded = outbound is not { XrayAllowed: true };
            var carries = enabled && !excluded && ways.IsAlive(member);
            var picked = outbound is not null && leg.Exit.Marks.Contains(outbound.Mark);
            var state = new RouteTestMember(member, enabled, carries, picked) { Excluded = excluded };
            members.Add(state);
        }

        var grouped = group is not null;
        var strategy = group?.Strategy ?? string.Empty;
        var selection = Selection(ways, leg, group);
        return new RouteTestExit(name, grouped, strategy, members) { Selection = selection };
    }

    private static string Selection(RouteWays ways, RouteLeg leg, Balancer? group)
    {
        if (leg.IsHeld)
        {
            return leg.Fault?.Code ?? "outbound-down";
        }
        if (group is null)
        {
            return string.Empty;
        }

        var (_, available) = ways.Members(group);
        if (available.Length == 1)
        {
            return ways.IsAlive(available[0].Name) ? "only" : "fallback";
        }
        if (group.Strategy == BalanceStrategy.Best && !ways.CanCompare(available))
        {
            return "incomparable";
        }
        if (group.Strategy == BalanceStrategy.LeastLoad && !ways.HasLoad(available))
        {
            return "load-unavailable";
        }
        return group.Strategy;
    }
}
