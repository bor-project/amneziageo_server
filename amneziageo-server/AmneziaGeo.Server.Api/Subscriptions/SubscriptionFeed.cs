using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Traffic;

namespace AmneziaGeo.Server.Api.Subscriptions;

/// <summary>
/// Gathers what a subscription hands out.
/// </summary>
public sealed class SubscriptionFeed : ISubscriptionSource, ISubscriptionSetSource
{
    private readonly ClientStore _clients;

    private readonly ConfigStore _configs;

    private readonly TemplateStore _templates;

    private readonly TrafficLedger _ledger;

    private readonly DnsStore _dns;

    private readonly DnsState _resolver;

    private readonly DnsHolders _holders;

    private readonly PanelStore _panels;
    private readonly WebOptions _options;
    private readonly ProxyCertificates? _certificates;
    private readonly SubscriptionState? _subscriptions;
    private readonly TransportProxyStore? _proxies;
    private readonly PanelSettings? _runningPanel;
    private readonly ServiceServer? _runtime;
    private readonly IServiceProvider? _services;
    private readonly CertificateSelection? _selection;
    private readonly IXraySubscriptionSource? _xray;

    /// <summary>
    /// ctor
    /// </summary>
    public SubscriptionFeed(
        ClientStore clients,
        ConfigStore configs,
        TemplateStore templates,
        TrafficLedger ledger,
        DnsStore dns,
        DnsState resolver,
        DnsHolders holders,
        PanelStore panels,
        WebOptions? options = null,
        ProxyCertificates? certificates = null,
        SubscriptionState? subscriptions = null,
        TransportProxyStore? proxies = null,
        PanelSettings? runningPanel = null,
        ServiceServer? runtime = null,
        IServiceProvider? services = null,
        CertificateSelection? selection = null,
        IXraySubscriptionSource? xray = null)
    {
        _clients = clients;
        _configs = configs;
        _templates = templates;
        _ledger = ledger;
        _dns = dns;
        _resolver = resolver;
        _holders = holders;
        _panels = panels;
        _options = options ?? new WebOptions();
        _certificates = certificates;
        _subscriptions = subscriptions;
        _proxies = proxies;
        _runningPanel = runningPanel;
        _runtime = runtime;
        _services = services;
        _selection = selection;
        _xray = xray;
    }

    /// <summary>
    /// Returns what a subscription hands out, null when no client carries it, naming the configurations with the host
    /// the subscription is read at for an endpoint that names none.
    /// </summary>
    public Task<ClientFeed?> ReadAsync(string id, string host, CancellationToken ct) =>
        ReadAsync(id, host, keep: true, ct);

    /// <inheritdoc />
    public Task<SubscriptionSet?> ReadSetAsync(string id, string host, CancellationToken ct)
    {
        var query = new XraySubscriptionQuery(null);
        return ReadSetAsync(id, host, query, ct);
    }

    public async Task<SubscriptionSet?> ReadSetAsync(
        string id,
        string host,
        XraySubscriptionQuery query,
        CancellationToken ct)
    {
        var xray = _xray is null ? null : await _xray.ReadXrayAsync(id, query, ct).ConfigureAwait(false);
        var source = query.IncludeRouting && xray?.Available != false
            ? _services?.GetService<MixedRoutingSource>() : null;
        if (source is null)
        {
            var awg = await ReadAsync(id, host, keep: false, ct).ConfigureAwait(false);
            return awg is null && xray is null ? null : new SubscriptionSet(awg, xray);
        }

        var (endpoints, members) = await GroupAsync(id, ct).ConfigureAwait(false);
        if (members.Count == 0 && xray is null)
        {
            return null;
        }

        var settings = await ReadProfileSettingsAsync(ct).ConfigureAwait(false);
        var feed = members.Count == 0 ? null
            : await BuildAsync(endpoints, members, host, keep: false, ct, profileSettings: settings).ConfigureAwait(false);
        var set = new SubscriptionSet(feed, xray);
        var routing = await source.ReadAsync(set, endpoints, members, settings, _resolver.IsRunning, ct,
            includeRestricted: query.IncludeRestrictedRouting).ConfigureAwait(false);
        return set with { Routing = routing };
    }

    /// <inheritdoc />
    public async Task<string?> RevisionAsync(
        string id,
        string host,
        SubscriptionSettings settings,
        CancellationToken ct)
    {
        var feed = await ReadAsync(id, host, keep: false, ct, linksOnly: true).ConfigureAwait(false);
        if (feed is null || _subscriptions?.Current is { } current
            && (settings.Rebinds(current) || current.Prefix != settings.Prefix
                || !current.Domains.SequenceEqual(settings.Domains, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        return SubscriptionAnswer.Revision(feed.Body);
    }

    private async Task<ClientFeed?> ReadAsync(
        string id,
        string host,
        bool keep,
        CancellationToken ct,
        bool linksOnly = false)
    {
        var (endpoints, members) = await GroupAsync(id, ct).ConfigureAwait(false);
        if (members.Count == 0)
        {
            return null;
        }

        return await BuildAsync(endpoints, members, host, keep, ct, linksOnly).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<ServerConfig> Endpoints, IReadOnlyList<TunnelClient> Members)> GroupAsync(
        string id,
        CancellationToken ct)
    {
        var members = await _clients.SubscribedAsync(id, ct).ConfigureAwait(false);
        var endpoints = members.Count == 0 ? [] : await _configs.ListAsync(ct).ConfigureAwait(false);
        return (endpoints, members);
    }

    internal async Task<PersonalFile?> PersonalAsync(
        long endpointId,
        long memberId,
        string host,
        CancellationToken ct)
    {
        var member = await _clients.FindAsync(memberId, ct).ConfigureAwait(false);
        if (member is null || member.ConfigId != endpointId || member.SubscriptionId.Length != 0
            || member.Address.Count == 0 || _ledger.IsSpent(member))
        {
            return null;
        }

        var endpoint = await _configs.FindAsync(endpointId, ct).ConfigureAwait(false);
        if (endpoint is null || !FederationReplicaFeeds.Eligible(member, endpoint, "amnezia"))
        {
            return null;
        }

        var endpoints = new[] { endpoint };
        var members = new[] { member };
        var settings = await ReadProfileSettingsAsync(ct).ConfigureAwait(false);
        var templateId = member.TemplateId ?? 0;
        var template = settings.Templates.GetValueOrDefault(templateId);
        if (template?.RoutesOnDemand == true)
        {
            var templates = new Dictionary<long, ClientTemplate>(settings.Templates);
            template = template with { RoutesOnDemand = false };
            templates[templateId] = template;
            settings = settings with { Templates = templates };
        }

        var feed = await BuildAsync(endpoints, members, host, keep: false, ct, profileSettings: settings)
            .ConfigureAwait(false);
        var sheet = feed.Sheets.SingleOrDefault();
        if (sheet is null || _ledger.IsSpent(member))
        {
            return null;
        }

        var routes = settings.Network(endpoint, member, template, _resolver.IsRunning);
        return new PersonalFile(sheet.Name, sheet.Link) { Network = routes };
    }

    internal Task<ClientFeed> ReplicaAsync(
        ServerConfig endpoint,
        TunnelClient member,
        ProfileSettings settings,
        CancellationToken ct)
    {
        var host = endpoint.Host.Trim('[', ']');
        return BuildAsync([endpoint], [member], host, keep: false, ct, linksOnly: true, profileSettings: settings);
    }

    internal async Task<FederationPublicProfile?> PublicReplicaAsync(ServerConfig endpoint, TunnelClient member, CancellationToken ct)
    {
        var settings = await ReadProfileSettingsAsync(ct).ConfigureAwait(false);
        return PublicReplica(endpoint, member, settings);
    }

    internal static FederationPublicProfile? PublicReplica(
        ServerConfig endpoint,
        TunnelClient member,
        ProfileSettings settings)
    {
        var template = member.TemplateId is { } templateId ? settings.Templates.GetValueOrDefault(templateId) : null;
        var served = DnsHandout.For(endpoint, settings.Handing, settings.KeptOut);
        var offered = DnsHandout.For(endpoint, settings.Offering, settings.KeptOut);
        var dns = ClientText.Dns(endpoint, member, template, served, offered, settings.Files);
        return FederationPublicProfile.Create(member.Id, member.PublicKey, endpoint.PublicKey, endpoint.Host,
            endpoint.ListenPort, member.Address, ClientText.Routed(endpoint, member, template, dns),
            dns.Servers, template?.Mtu ?? endpoint.Mtu, template?.Keepalive ?? endpoint.Keepalive);
    }

    internal async Task<ProfileSettings> ReadProfileSettingsAsync(CancellationToken ct)
    {
        var listed = await _templates.EffectiveListAsync(ct).ConfigureAwait(false);
        var templates = listed.ToDictionary(item => item.Id);
        var held = await _dns.ReadAsync(ct).ConfigureAwait(false);
        var handing = _resolver.Handing ?? held with { IsEnabled = false };
        var offering = _resolver.Chosen ?? held;
        return new ProfileSettings(templates, handing, offering, _resolver.KeptOut, held.Files);
    }

    internal sealed record ProfileSettings(
        IReadOnlyDictionary<long, ClientTemplate> Templates,
        DnsSettings Handing,
        DnsSettings Offering,
        IReadOnlyList<string> KeptOut,
        DnsFiles Files)
    {
        internal RouteSet Network(
            ServerConfig endpoint,
            TunnelClient member,
            ClientTemplate? template,
            bool running)
        {
            var names = DnsHandout.For(endpoint, Handing, KeptOut);
            var offered = DnsHandout.For(endpoint, Offering, KeptOut);
            var line = ClientText.Dns(endpoint, member, template, names, offered, Files);
            return ProfileRoutesOffer.Network(endpoint, member, template, line, running);
        }
    }

    private async Task<ClientFeed> BuildAsync(
        IReadOnlyList<ServerConfig> endpoints,
        IReadOnlyList<TunnelClient> members,
        string host,
        bool keep,
        CancellationToken ct,
        bool linksOnly = false,
        ProfileSettings? profileSettings = null)
    {
        var shared = profileSettings ?? await ReadProfileSettingsAsync(ct).ConfigureAwait(false);
        var (templates, handing, offering, keptOut, files) = shared;
        var settings = await _panels.ReadAsync(ct).ConfigureAwait(false);
        var naming = settings.NameTemplate;
        var configuredProxies = _proxies is null ? Array.Empty<TransportProxyEntity>() : await _proxies.ListAsync(ct).ConfigureAwait(false);

        var listenerFiles = new Dictionary<int, ServiceCertificateFiles?>();
        if (_runtime is not null)
        {
            var used = members.Where(member => member.IsEnabled && member.PrivateKey.Length > 0).Select(member => member.ConfigId).ToHashSet();
            foreach (var port in endpoints.Where(endpoint => endpoint.IsEnabled && used.Contains(endpoint.Id)).Select(ConfigServices.Port).Distinct())
            {
                listenerFiles.Add(port, await _runtime.CertificateFilesAsync(port, ct).ConfigureAwait(false));
            }
        }

        var proxyLists = _services is null ? null
            : await ProxyOffer.ConfigsAsync(_services, endpoints, members, templates, host, ct).ConfigureAwait(false);

        var identities = new Dictionary<long, ServiceTlsIdentity?>();
        var running = _runningPanel ?? settings;
        var updateSources = await UpdatesOffer.ConfigAsync(_services, running, host, endpoints, null, ct).ConfigureAwait(false);
        var feed = ClientFeed.Of(
            endpoints,
            members,
            templates,
            _ledger.Used,
            endpoint => DnsHandout.For(endpoint, handing, keptOut),
            (endpoint, member) => ClientText.Title(endpoint, member, naming, host),
            endpoint => DnsHandout.For(endpoint, offering, keptOut),
            files,
            Trust,
            Accounting,
            proxyLists,
            updateSources,
            linksOnly);
        if (keep)
        {
            await KeepAsync(
                endpoints,
                members,
                templates,
                endpoint => DnsHandout.For(endpoint, handing, keptOut),
                endpoint => DnsHandout.For(endpoint, offering, keptOut),
                files,
                ct).ConfigureAwait(false);
        }

        return feed;

        (ClientUsage Used, long Limit) Accounting(TunnelClient member)
        {
            var current = _ledger.Of(member);
            return current.Limits is { } limits
                ? (new ClientUsage(limits.RxBytes, limits.TxBytes),
                    limits.Policy.QuotaAction == TrafficQuotaAction.Block ? limits.Policy.QuotaBytes : 0)
                : (current.Used, member.DailyLimit);
        }

        ServiceTlsIdentity? Trust(ServerConfig endpoint)
        {
            if (identities.TryGetValue(endpoint.Id, out var identity))
            {
                return identity;
            }

            var files = listenerFiles.GetValueOrDefault(ConfigServices.Port(endpoint));
            var selected = _runtime is not null && files is null ? null
                : ServiceTrust.Of(endpoint, _options, _runtime is null ? _runningPanel ?? settings : settings, publicName: host,
                    subscription: _subscriptions?.Current, proxies: _certificates, configured: configuredProxies, selectedFiles: files,
                    selection: _selection);
            identities.Add(endpoint.Id, selected);
            return selected;
        }
    }

    /// <inheritdoc />
    public Task<bool> HasKeyAsync(string id, string publicKey, CancellationToken ct) =>
        _clients.SubscriptionHasKeyAsync(id, publicKey, ct);

    // Keeps which of the clients the subscription hands out were handed a file that names the resolver.
    private Task KeepAsync(
        IReadOnlyList<ServerConfig> endpoints,
        IReadOnlyList<TunnelClient> members,
        IReadOnlyDictionary<long, ClientTemplate> templates,
        Func<ServerConfig, IReadOnlyList<string>> resolver,
        Func<ServerConfig, IReadOnlyList<string>> panel,
        DnsFiles files,
        CancellationToken ct)
    {
        var named = new List<long>();
        var unnamed = new List<long>();
        foreach (var endpoint in endpoints.Where(one => one.IsEnabled))
        {
            var names = resolver(endpoint);
            var picked = panel(endpoint);
            foreach (var member in members.Where(one => one.ConfigId == endpoint.Id && one.IsEnabled && one.PrivateKey.Length > 0))
            {
                var template = templates.GetValueOrDefault(member.TemplateId ?? 0);
                (ClientText.Dns(endpoint, member, template, names, picked, files).IsPanel ? named : unnamed).Add(member.Id);
            }
        }

        return _holders.HandedAsync(_clients, named, unnamed, ct);
    }
}
