using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class MixedRoutingSource
{
    private readonly RoutingCatalogSource _catalog;
    private readonly IConfiguration _configuration;
    private readonly ProfileAdmission? _admission;
    private readonly XrayStandIns? _standIns;

    /// <summary>
    /// ctor
    /// </summary>
    public MixedRoutingSource(
        RoutingCatalogSource catalog,
        IConfiguration configuration,
        ProfileAdmission? admission = null,
        XrayStandIns? standIns = null)
    {
        _catalog = catalog;
        _configuration = configuration;
        _admission = admission;
        _standIns = standIns;
    }

    internal async Task<MixedRoutingSnapshot> ReadAsync(
        SubscriptionSet set,
        IReadOnlyList<ServerConfig> endpoints,
        IReadOnlyList<TunnelClient> members,
        SubscriptionFeed.ProfileSettings settings,
        bool running,
        CancellationToken ct,
        bool includeRestricted = false)
    {
        var profiles = new List<Assignment>();
        if (set.Awg is { Sheets.Count: > 0 } feed)
        {
            var peers = members.ToDictionary(member => member.Id);
            var configs = endpoints.ToDictionary(endpoint => endpoint.Id);
            foreach (var sheet in feed.Sheets)
            {
                if (sheet.MemberId <= 0 || sheet.Link.Length == 0)
                {
                    continue;
                }

                var id = ConfigItems.Id(sheet.MemberId);
                if (_admission is not null)
                {
                    var access = await _admission.ReadAsync("awg", id, ct).ConfigureAwait(false);
                    if (access.Restricted)
                    {
                        continue;
                    }
                }

                var peer = peers[sheet.MemberId];
                var endpoint = configs[sheet.EndpointId];
                var template = settings.Templates.GetValueOrDefault(peer.TemplateId ?? 0);
                var network = settings.Network(endpoint, peer, template, running);
                var awg = new Assignment(id, template, network);
                profiles.Add(awg);
            }
        }

        if (set.Xray is { Available: true } xray)
        {
            foreach (var member in xray.Members)
            {
                if (member.RequiresDevice && !includeRestricted)
                {
                    continue;
                }

                var id = $"xray-{member.Id:D}";
                var templateId = XrayProfileTemplate.TemplateId(_configuration, member.Id);
                var template = templateId is { } key ? settings.Templates.GetValueOrDefault(key) : null;
                var network = XrayProfileRoutes.Network(template, member.Id, _standIns, settings.Files);
                var profile = new Assignment(id, template, network);
                profiles.Add(profile);
            }
        }

        return await SnapshotAsync(profiles, ct).ConfigureAwait(false);
    }

    private async Task<MixedRoutingSnapshot> SnapshotAsync(
        IReadOnlyList<Assignment> profiles,
        CancellationToken ct)
    {
        var ids = profiles.SelectMany(profile => profile.Template?.Presets ?? []).Distinct().ToArray();
        var presets = await _catalog.PresetsAsync(ids, ct).ConfigureAwait(false);
        var names = presets.ToDictionary(preset => preset.Id, preset => preset.Uid);
        var assignments = profiles.Select(profile => profile.Project(names)).ToArray();
        if (presets.Count == 0)
        {
            return new MixedRoutingSnapshot(assignments, [], null);
        }

        var unique = presets.DistinctBy(preset => preset.Uid, StringComparer.Ordinal)
            .OrderBy(preset => preset.Uid, StringComparer.Ordinal);
        var projection = PresetsOffer.Project(unique, false, string.Empty);
        var lists = projection.Lists.Select(item => JsonSerializer.SerializeToElement(item, FederationProtocol.Json)).ToArray();
        var enabled = await _catalog.SourcesAsync(ct).ConfigureAwait(false);
        var sources = JsonSerializer.SerializeToElement(enabled, FederationProtocol.Json);
        return new MixedRoutingSnapshot(assignments, lists, sources);
    }

    private sealed record Assignment(string Id, ClientTemplate? Template, RouteSet? Network)
    {
        internal MixedProfileData Project(IReadOnlyDictionary<long, string> names)
        {
            var routes = Routes();
            var presets = Template?.Presets.Select(id => names[id]).Distinct(StringComparer.Ordinal).ToArray() ?? [];
            var only = Template?.PresetsOnly == true;
            return new MixedProfileData(Id, routes, presets, only);
        }

        private MixedRouteData? Routes()
        {
            if (Network is null)
            {
                return null;
            }

            var onDemand = Template?.RoutesOnDemand == true;
            var addresses = Network.Addresses.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var dns = Network.Dns.Distinct(StringComparer.Ordinal).ToArray();
            var pools = Network.Pools.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var fake = pools.Length > 0;
            return new MixedRouteData(onDemand, addresses, dns, fake, pools);
        }
    }
}
