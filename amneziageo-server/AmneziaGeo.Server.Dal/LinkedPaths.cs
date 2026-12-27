using System.Text.Json;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

internal sealed class LinkedPaths(AppDbContext db)
{
    internal async Task<IReadOnlyList<OutboundConfig>> ResolveAsync(IReadOnlyList<OutboundConfig> outbounds, CancellationToken ct)
    {
        var names = outbounds.Where(one => OutboundKind.HasAwg(one.Kind)).Select(one => one.Name).ToArray();
        if (names.Length == 0)
        {
            return outbounds;
        }

        var uses = (await UsesAsync(names, 0, 0, ct).ConfigureAwait(false)).ToLookup(one => one.Way, StringComparer.Ordinal);
        return [.. outbounds.Select(one =>
        {
            var choices = uses[one.Name].Select(use => use.Choice).OfType<string>()
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            return choices.Length switch
            {
                0 => one,
                1 => one with { UsageProxy = choices[0] },
                _ => one with { UsageProxy = OutboundConfig.ConflictingProxy },
            };
        })];
    }

    internal Task<RouteFault?> CheckAsync(RouteRule rule, RouteRule? held, CancellationToken ct)
    {
        if (rule.Action != RouteAction.Out)
        {
            return Task.FromResult<RouteFault?>(null);
        }

        var next = new PathUse(rule.Outbound, rule.ProxyChoice);
        var previous = held?.Action == RouteAction.Out ? new PathUse(held.Outbound, held.ProxyChoice) : null;
        return CheckAsync([next], previous is null ? [] : [previous], rule.IsEnabled, held?.Id ?? 0, 0, ct);
    }

    internal async Task<RouteFault?> CheckAsync(
        Balancer balancer,
        Balancer? held,
        CancellationToken ct)
    {
        var result = await PrepareAsync(balancer, held, ct).ConfigureAwait(false);
        return result.Fault;
    }

    internal async Task<(Balancer Value, RouteFault? Fault)> PrepareAsync(
        Balancer balancer,
        Balancer? held,
        CancellationToken ct)
    {
        if (balancer.ProxyChoices.Keys.Any(name => !balancer.Members.Contains(name, StringComparer.Ordinal)))
        {
            var invalid = new RouteFault("outbound-proxy-unavailable", "a proxy must belong to a balancer member");
            return (balancer, invalid);
        }

        var choices = new Dictionary<string, string>(balancer.ProxyChoices, StringComparer.Ordinal);
        var next = Members(balancer);
        var previous = held is null ? [] : Members(held);
        var id = held?.Id ?? 0;
        var fault = await CheckAsync(next, previous, balancer.IsEnabled, 0, id, ct, choices).ConfigureAwait(false);
        return (balancer with { ProxyChoices = choices }, fault);
    }

    private static PathUse[] Members(Balancer balancer) =>
        balancer.Members.Select(name =>
        {
            var choice = balancer.ProxyChoices.GetValueOrDefault(name);
            return new PathUse(name, choice);
        }).ToArray();

    private async Task<RouteFault?> CheckAsync(
        IReadOnlyList<PathUse> next,
        IReadOnlyList<PathUse> previous,
        bool enabled,
        long rule,
        long balancer,
        CancellationToken ct,
        Dictionary<string, string>? memberChoices = null)
    {
        var names = next.Select(one => one.Way).Distinct(StringComparer.Ordinal).ToArray();
        var ways = await db.Outbounds.AsNoTracking().Where(one => names.Contains(one.Name))
            .Select(one => new { one.Name, one.Kind, one.DiscoveryJson }).ToDictionaryAsync(one => one.Name, ct).ConfigureAwait(false);
        var other = enabled
            ? (await UsesAsync(names, rule, balancer, ct).ConfigureAwait(false)).ToLookup(one => one.Way, StringComparer.Ordinal)
            : Enumerable.Empty<PathUse>().ToLookup(one => one.Way, StringComparer.Ordinal);

        foreach (var use in next)
        {
            if (!ways.TryGetValue(use.Way, out var outbound) || !OutboundKind.HasAwg(outbound.Kind))
            {
                if (outbound?.Kind == OutboundKind.Xray && use.Choice == string.Empty && memberChoices is not null)
                {
                    memberChoices.Remove(use.Way);
                    continue;
                }

                if (use.Choice is not null)
                {
                    return Unavailable(use.Way);
                }
                continue;
            }

            var discovery = OutboundStore.ReadDiscovery(outbound.DiscoveryJson);
            if (!previous.Contains(use) && use.Choice is { Length: > 0 } id
                && (id == OutboundConfig.ConfiguredProxy ? outbound.Kind != OutboundKind.Ws
                    : !discovery.Offers.Any(offer => offer.Id == id && offer.Compatible)))
            {
                return Unavailable(use.Way);
            }

            if (use.Choice is { } wanted && other[use.Way].Any(one => one.Choice is { } choice && choice != wanted))
            {
                return new RouteFault("outbound-proxy-conflict", $"'{use.Way}' is already used with a different proxy choice");
            }
        }

        return null;
    }

    private async Task<List<PathUse>> UsesAsync(string[] names, long rule, long balancer, CancellationToken ct)
    {
        var routes = await db.Rules.AsNoTracking().Where(one => one.Id != rule && one.IsEnabled
                && one.Action == RouteAction.Out && names.Contains(one.Outbound))
            .Select(one => new PathUse(one.Outbound, one.ProxyChoice)).ToListAsync(ct).ConfigureAwait(false);
        var groups = await db.Balancers.AsNoTracking().Where(one => one.Id != balancer && one.IsEnabled)
            .Select(one => new { one.Members, one.ProxyChoices }).ToListAsync(ct).ConfigureAwait(false);
        var wanted = names.ToHashSet(StringComparer.Ordinal);
        foreach (var row in groups)
        {
            var choices = ReadChoices(row.ProxyChoices);
            foreach (var name in row.Members.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(wanted.Contains))
            {
                routes.Add(new PathUse(name, choices.GetValueOrDefault(name)));
            }
        }

        return routes;
    }

    internal static Dictionary<string, string> ReadChoices(string text) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? [];

    internal static string WriteChoices(IReadOnlyDictionary<string, string> choices) => JsonSerializer.Serialize(choices);

    private static RouteFault Unavailable(string way) =>
        new("outbound-proxy-unavailable", $"the proxy cannot be used for '{way}'");

    private sealed record PathUse(string Way, string? Choice);
}
