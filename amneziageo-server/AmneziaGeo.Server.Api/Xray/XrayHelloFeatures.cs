using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayHelloFeatures
{
    private readonly IServiceProvider _services;
    private readonly IConfiguration _configuration;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayHelloFeatures(IServiceProvider services, IConfiguration configuration)
    {
        _services = services;
        _configuration = configuration;
    }

    internal async Task<HelloOfferBuilder> ReadAsync(
        HttpContext context,
        XrayConfigurationEntity row,
        FederationSigningIdentity identity,
        string subscription,
        DateTimeOffset now,
        bool requiresDevice,
        IReadOnlyList<string> managed,
        CancellationToken ct)
    {
        var features = new HelloOfferBuilder();
        var sources = _services.GetRequiredService<SourcesOffer>();
        if (await sources.ReadAsync(context, false, ct).ConfigureAwait(false) is { } geo)
        {
            features.Add(FeatureNames.Sources, geo);
        }

        var updates = _services.GetRequiredService<UpdatesOffer>();
        if (await updates.OutsideAsync(context, ct).ConfigureAwait(false) is { } releases)
        {
            features.Add(FeatureNames.Updates, releases);
        }

        var template = await TemplateAsync(row.Id, ct).ConfigureAwait(false);
        if (!managed.Contains(ProfileRoutes.Feature) && ProfileRoutes.Requested(context))
        {
            var routes = await XrayProfileRoutes.HelloAsync(_services, row.Id, template, ct).ConfigureAwait(false);
            if (routes is not null)
            {
                var response = routes.Conditional(context);
                features.Add(ProfileRoutes.Feature, response);
            }
        }

        if (!managed.Contains(FeatureNames.Presets) && template is { Presets.Count: > 0 })
        {
            var store = _services.GetRequiredService<PresetStore>();
            var presets = await store.ListAsync(template.Presets, ct).ConfigureAwait(false);
            if (presets.Count > 0)
            {
                var name = row.Client.Name;
                var lists = PresetsOffer.Project(presets, template.PresetsOnly, name);
                features.Add(FeatureNames.Presets, lists);
            }
        }

        if (await DnsAsync(template, ct).ConfigureAwait(false) is { } dns)
        {
            features.Add(FeatureNames.Dns, dns);
        }

        if (requiresDevice)
        {
            return features;
        }

        var replicas = _services.GetRequiredService<FederationXrayHelloSources>();
        var mirrors = await replicas.OfferAsync(identity, row, subscription, now, ct).ConfigureAwait(false);
        if (mirrors.Length > 0)
        {
            features.Add("xraySources", mirrors);
        }

        return features;
    }

    internal async Task<ProfileRoutes?> RoutesAsync(
        HttpContext context,
        Guid profile,
        CancellationToken ct)
    {
        var template = await TemplateAsync(profile, ct).ConfigureAwait(false);
        var routes = await XrayProfileRoutes.HelloAsync(_services, profile, template, ct).ConfigureAwait(false);
        return routes?.Conditional(context);
    }

    private async Task<ClientTemplate?> TemplateAsync(Guid profile, CancellationToken ct)
    {
        if (XrayProfileTemplate.TemplateId(_configuration, profile) is not { } template)
        {
            return null;
        }

        var store = _services.GetRequiredService<TemplateStore>();
        var selected = template == 0 ? default(long?) : template;
        return await store.EffectiveAsync(selected, ct).ConfigureAwait(false);
    }

    private async Task<DnsFeature?> DnsAsync(ClientTemplate? template, CancellationToken ct)
    {
        var mode = template?.DnsMode ?? DnsChoice.Auto;
        var servers = template?.Dns ?? [];
        if (mode == DnsChoice.Auto)
        {
            var store = _services.GetRequiredService<DnsStore>();
            var held = await store.ReadAsync(ct).ConfigureAwait(false);
            mode = held.FilesMode;
            servers = held.FilesDns;
        }

        return mode switch
        {
            DnsChoice.Network => new DnsFeature(DnsChoiceName.Network, [], []),
            DnsChoice.Own when servers.Count > 0 => new DnsFeature(DnsChoiceName.Own, servers, []),
            _ => null
        };
    }
}
