using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Routing.Dns;

/// <summary>
/// The way out of the host the resolver asks its questions through.
/// </summary>
public static class DnsExit
{
    /// <summary>
    /// Returns the way out a question takes, handing the live members of a round balancer out by the turn.
    /// </summary>
    public static DnsWay Way(string name, RouteWays ways, long turn = 0)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(ways);

        if (name.Length == 0)
        {
            return DnsWay.Host;
        }

        if (ways.Outbound(name) is { } outbound)
        {
            if (!outbound.IsEnabled)
            {
                return DnsWay.Closed("outbound-off", $"the outbound '{name}' is turned off");
            }

            return ways.CanUse(outbound)
                ? new DnsWay(outbound.Mark, name, null)
                : new DnsWay(outbound.Mark, name, new DnsFault("outbound-down", $"the outbound '{name}' carries no traffic"));
        }

        return ways.Balancer(name) is { } balancer
            ? Spread(balancer, ways, turn)
            : DnsWay.Closed("unknown-outbound", $"there is no outbound or balancer called '{name}'");
    }

    /// <summary>
    /// Tells whether the panel holds an outbound or a balancer under a name.
    /// </summary>
    public static bool Knows(string name, IReadOnlyList<OutboundConfig> outbounds, IReadOnlyList<Balancer> balancers)
    {
        ArgumentNullException.ThrowIfNull(outbounds);
        ArgumentNullException.ThrowIfNull(balancers);

        var ways = new RouteWays(outbounds, balancers, null);

        return ways.Outbound(name) is not null || ways.Balancer(name) is not null;
    }

    private static DnsWay Spread(Balancer balancer, RouteWays ways, long turn)
    {
        if (!balancer.IsEnabled)
        {
            return DnsWay.Closed("balancer-off", $"the balancer '{balancer.Name}' is turned off");
        }

        var (members, live) = ways.Members(balancer);

        if (members.Length == 0)
        {
            return DnsWay.Closed("no-member", $"the balancer '{balancer.Name}' holds no outbound that is turned on");
        }

        if (live.Length == 0)
        {
            var message = $"nothing the balancer '{balancer.Name}' picks from carries traffic";

            return new DnsWay(members[0].Mark, members[0].Name, new DnsFault("no-live-member", message));
        }

        var pick = balancer.Strategy switch
        {
            BalanceStrategy.Random => live[Random.Shared.Next(live.Length)],
            BalanceStrategy.Weighted => Weighted(balancer, live),
            BalanceStrategy.Round or BalanceStrategy.RoundRobin => live[(int)(unchecked((ulong)turn) % (ulong)live.Length)],
            _ => ways.Preferred(balancer, live),
        };

        return new DnsWay(pick.Mark, pick.Name, null);
    }

    private static OutboundConfig Weighted(Balancer group, OutboundConfig[] live)
    {
        var total = live.Sum(member => group.WeightOf(member.Name));
        var slot = Random.Shared.Next(total);
        foreach (var member in live)
        {
            slot -= group.WeightOf(member.Name);
            if (slot < 0)
            {
                return member;
            }
        }
        throw new InvalidOperationException("The selected weight is outside the live group.");
    }
}
