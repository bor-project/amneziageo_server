using System.Net;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayRouteForecast
{
    internal static XrayRouteTestAnswer Describe(
        RoutePlan plan,
        XrayRouteInbound inbound,
        XrayRouteUser? client,
        XrayRouteQuestion question,
        XrayRouteResult result,
        string domainStrategy,
        bool hasResolver,
        string syncState)
    {
        var query = new RouteQuery
        {
            Name = question.IsAddress ? string.Empty : question.Host,
            Addresses = question.IsAddress ? [IPAddress.Parse(question.Host)] : result.Addresses,
            Inbound = XrayRouteBuilder.Selector(inbound.Id),
            Port = question.Port,
            SourcePort = question.SourcePort,
            Protocol = question.Network,
        };
        var selector = client is null ? string.Empty : XrayRouteBuilder.Selector(client.Id);
        var forecast = Predict(plan, query, selector, domainStrategy, hasResolver);
        var dns = forecast.Verdict == RouteProbe.Resolver || !question.IsAddress && hasResolver
            ? "panel" : question.IsAddress ? string.Empty : "xray";
        var details = RouteTestDetails.Describe(plan, query, forecast, inbound.Name, dns);
        var verdict = result.Outbound switch
        {
            XrayRouteBuilder.Block or XrayRouteBuilder.Probe => RouteProbe.Block,
            XrayRouteBuilder.Held => RouteProbe.Held,
            XrayRouteBuilder.Dns => RouteProbe.Resolver,
            XrayRouteBuilder.Direct => RouteProbe.Host,
            _ => result.Matched ? RouteProbe.Out : "default",
        };

        var way = plan.Ways.Outbounds.FirstOrDefault(one => XrayBalanceSlots.MatchesMark(result.Outbound, one.Mark));
        var known = way is not null || verdict is RouteProbe.Block or RouteProbe.Held or RouteProbe.Resolver or RouteProbe.Host;
        var tag = known ? result.Outbound : string.Empty;
        var selected = syncState == "applied" && way is not null ? way.Name : string.Empty;
        var groups = result.Balancers.Where(name => plan.Ways.Balancer(name) is not null).ToArray();
        var user = client?.Name ?? string.Empty;
        return new XrayRouteTestAnswer(inbound.Name, verdict, tag, groups, user, selected, syncState, details);
    }

    private static RouteVerdict Predict(
        RoutePlan plan,
        RouteQuery query,
        string selector,
        string domainStrategy,
        bool hasResolver)
    {
        if (hasResolver && query.Port == 53)
        {
            return new RouteVerdict(RouteProbe.Resolver, "intercept", null, []);
        }

        if (query.Name.Length > 0 && query.Addresses.Count > 0
            && !domainStrategy.Equals("IPOnDemand", StringComparison.OrdinalIgnoreCase))
        {
            var nameOnly = query with { Addresses = [] };
            var first = RouteProbe.TestClient(plan, nameOnly, selector);
            if (first.Leg is not null || !domainStrategy.Equals("IPIfNonMatch", StringComparison.OrdinalIgnoreCase))
            {
                return first;
            }
        }

        return RouteProbe.TestClient(plan, query, selector);
    }
}
