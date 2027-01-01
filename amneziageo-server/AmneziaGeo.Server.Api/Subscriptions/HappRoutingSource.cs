using System.Globalization;
using System.Net;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class HappRoutingSource : IHappRoutingSource
{
    private readonly ISubscriptionGeo _geo;
    private readonly SubscriptionState _state;
    private readonly ProfileRouteVersions _versions;

    /// <summary>
    /// ctor
    /// </summary>
    public HappRoutingSource(
        ISubscriptionGeo geo,
        SubscriptionState state,
        AppDbContext db,
        TimeProvider? clock = null)
    {
        _geo = geo;
        _state = state;
        _versions = new ProfileRouteVersions(db, clock);
    }

    public async Task<HappRouting?> ReadAsync(
        MixedRoutingSnapshot? routing,
        IReadOnlyList<string> members,
        string scope,
        Uri origin,
        CancellationToken ct)
    {
        if (routing?.For(members) is not { } allowed)
        {
            return null;
        }

        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var map = AllowedPresets(allowed.Presets, warnings);
        var assignments = allowed.Profiles.ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        var ordered = members.Where(assignments.ContainsKey).Select(id => assignments[id]).ToArray();
        var ids = ordered.SelectMany(profile => profile.Presets).Where(map.ContainsKey).Distinct(StringComparer.Ordinal);
        var candidates = ids.Select(id => map[id]).OrderByDescending(preset => preset.Default).ToArray();
        var required = ordered.Any(profile => profile.PresetsOnly);
        if (candidates.Length == 0)
        {
            return new HappRouting([], warnings, required);
        }

        var geo = await _geo.ReadAsync(ct).ConfigureAwait(false);
        var settings = _state.Current;
        var profiles = new List<HappProfile>();
        foreach (var preset in candidates)
        {
            var assigned = ordered.Where(profile => profile.Presets.Contains(preset.Id, StringComparer.Ordinal)).ToArray();
            var value = Project(preset, assigned, geo, warnings);
            if (geo is not null)
            {
                value = value with
                {
                    Geoipurl = geo.IpKeys.Length > 0 ? geo.Address(settings, origin, "geoip") : null,
                    Geositeurl = geo.SiteKeys.Length > 0 ? geo.Address(settings, origin, "geosite") : null,
                };
            }

            var payload = JsonSerializer.Serialize(value, FederationProtocol.Json);
            var revision = SubscriptionAnswer.ConfigRevision(payload);
            var identity = SubscriptionAnswer.ConfigRevision(scope + "\n" + origin.Authority + "\n" + preset.Id);
            var key = "happ/" + identity;
            var updated = await _versions.UpdateAsync(key, revision, 1000, ct).ConfigureAwait(false);
            var timestamp = updated.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            profiles.Add(value with { LastUpdated = timestamp });
        }

        return new HappRouting(profiles, warnings, required);
    }

    private static Dictionary<string, PresetItem> AllowedPresets(
        JsonElement[] elements,
        HashSet<string> warnings)
    {
        var items = new Dictionary<string, PresetItem>(StringComparer.Ordinal);
        foreach (var element in elements)
        {
            try
            {
                var preset = element.Deserialize<PresetItem>(FederationProtocol.Json);
                if (preset is not { Id.Length: > 0, Name.Length: > 0, Rules: not null } || !items.TryAdd(preset.Id, preset))
                {
                    warnings.Add("invalid-preset");
                }
            }
            catch (JsonException)
            {
                warnings.Add("invalid-preset");
            }
        }

        return items;
    }

    private static HappProfile Project(
        PresetItem preset,
        IReadOnlyList<MixedProfileData> assigned,
        SubscriptionGeoFiles? geo,
        HashSet<string> warnings)
    {
        var sides = new Dictionary<string, RuleSet>(StringComparer.Ordinal)
        {
            ["proxy"] = new(),
            ["direct"] = new(),
            ["block"] = new(),
        };
        foreach (var rule in preset.Rules)
        {
            var pair = rule.Split('|', 2);
            if (pair.Length != 2 || !sides.TryGetValue(pair[0], out var group))
            {
                warnings.Add("unsupported-rule");
                continue;
            }

            Place(pair[1], group, geo, warnings);
        }

        if (preset.AllUdp)
        {
            warnings.Add("all-udp-policy");
        }
        if (preset.ReadOnly)
        {
            warnings.Add("read-only-preset");
        }

        var proxy = sides["proxy"];
        var direct = sides["direct"];
        var block = sides["block"];
        var id = preset.Id.Length > 12 ? preset.Id[..12] : preset.Id;
        var name = $"AmneziaGeo {id}";
        var mode = preset.Full ? "true" : "false";
        var profile = new HappProfile(name, mode, string.Empty,
            [.. proxy.Sites], [.. proxy.Ip], [.. direct.Sites], [.. direct.Ip], [.. block.Sites], [.. block.Ip]);
        var network = assigned.Select(item => item.Routes).OfType<MixedRouteData>().ToArray();
        if (network.Any(item => item.FakeDns))
        {
            warnings.Add("server-fakedns");
        }

        var dns = network.SelectMany(item => item.Dns.Take(1)).Distinct(StringComparer.Ordinal).ToArray();
        if (dns.Length > 1)
        {
            warnings.Add("conflicting-server-dns");
        }

        if (dns is [var address] && IPAddress.TryParse(address, out _))
        {
            return profile with { RemoteDNSType = "DoU", RemoteDNSIP = address };
        }

        return profile;
    }

    private static void Place(
        string rule,
        RuleSet group,
        SubscriptionGeoFiles? geo,
        HashSet<string> warnings)
    {
        var type = rule.Split(':', 2);
        if (type is not [var kind, { Length: > 0 } value])
        {
            warnings.Add("unsupported-rule");
            return;
        }

        switch (kind)
        {
            case "domain":
                group.Sites.Add(rule);
                break;
            case "cidr":
                if (IPAddress.TryParse(value, out _) || IPNetwork.TryParse(value, out _))
                {
                    group.Ip.Add(value);
                }
                else
                {
                    warnings.Add("unsupported-rule");
                }
                break;
            case "geoip":
            case "geosite":
                var keys = kind == "geoip" ? geo?.IpKeys : geo?.SiteKeys;
                var tag = value.Split('@', 2)[0];
                if (keys?.Contains(tag, StringComparer.OrdinalIgnoreCase) != true)
                {
                    warnings.Add("unavailable-geo-tag");
                    break;
                }

                var list = kind == "geoip" ? group.Ip : group.Sites;
                list.Add(rule);
                break;
            case "app":
                warnings.Add("per-app-routing");
                break;
            default:
                warnings.Add("unsupported-rule");
                break;
        }
    }

    private sealed class RuleSet
    {
        internal HashSet<string> Sites { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Ip { get; } = new(StringComparer.Ordinal);
    }
}
