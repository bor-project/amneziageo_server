using System.Net;
using AmneziaGeo.Server.Routing.Names;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Routing.Dns;

/// <summary>
/// Selects a sticky DNS route by client address.
/// </summary>
public static class DnsSticky
{
    public static DnsWay Way(Balancer balancer, RouteWays ways, IPAddress client)
    {
        if (!balancer.IsEnabled)
        {
            return DnsWay.Closed("balancer-off", $"the balancer '{balancer.Name}' is turned off");
        }

        var (_, members) = ways.Members(balancer);
        if (members.Length == 0)
        {
            return DnsWay.Closed("no-live-member", $"the balancer '{balancer.Name}' has no live member");
        }

        var exit = RouteExit.Distribute(balancer, members);
        var address = client.GetAddressBytes();
        var mark = exit.ForClient(address);
        var picked = members.First(one => one.Mark == mark);

        return new DnsWay(picked.Mark, picked.Name, null);
    }

    public static uint Hash(ReadOnlySpan<byte> address, uint seed)
    {
        if (address.Length is not (4 or 16))
        {
            throw new ArgumentException("the address contains neither four nor sixteen bytes", nameof(address));
        }

        return NameMarks.Hash(address, seed);
    }
}
