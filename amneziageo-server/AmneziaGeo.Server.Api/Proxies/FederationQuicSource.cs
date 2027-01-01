using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Proxies;

internal sealed class FederationQuicSource : IFederationQuicSource
{
    private readonly ComponentRuntime _components;
    private readonly TransportProxyStore _store;
    private readonly PanelSettings _panel;
    private readonly WebOptions _web;
    private readonly CertificateSelection _certificates;
    private readonly ServiceServer _runtime;
    private readonly LinkedProxyCredentials _credentials;
    private readonly PackageLinkedQuic _package;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationQuicSource(
        ComponentRuntime components,
        TransportProxyStore store,
        PanelSettings panel,
        WebOptions web,
        CertificateSelection certificates,
        ServiceServer runtime,
        LinkedProxyCredentials credentials,
        PackageLinkedQuic package)
    {
        _components = components;
        _store = store;
        _panel = panel;
        _web = web;
        _certificates = certificates;
        _runtime = runtime;
        _credentials = credentials;
        _package = package;
    }

    public async Task<FederationQuicOffer[]> ReadAsync(
        FederationExchangeState peer,
        ProxyDestination target,
        long[] ids,
        CancellationToken ct)
    {
        if (!_components.EmbeddedProxy)
        {
            return await _package.ReadAsync(peer, target, ids, ct).ConfigureAwait(false);
        }

        if (peer.Credentials is not { } link)
        {
            return [];
        }

        var selected = await _store.SelectedAsync(ids, ct).ConfigureAwait(false);
        var proxies = selected.Where(proxy => proxy is { IsEnabled: true, Hosted: true, Transport: "quic" }
            && !_runtime.Faults.ContainsKey(-proxy.Id)).ToArray();
        if (proxies.Length == 0)
        {
            return [];
        }

        var chain = Listening.Chain(_web, _panel);
        var key = Listening.Key(_web, _panel);
        var policies = await _store.TargetsAsync(proxies, ct).ConfigureAwait(false);
        var credentials = await _credentials.ReadAsync(proxies, policies, ct).ConfigureAwait(false);
        var offers = new List<FederationQuicOffer>();
        foreach (var proxy in proxies)
        {
            var policy = policies[proxy.Id];
            var host = FederationCatalogContract.Host(proxy.Host);
            if (host is null || !ProxyTargetRules.Allows(policy, target.Host, target.Port)
                || ProxySecurity.Check(proxy, out var pin, chain, key, selection: _certificates) is not null)
            {
                continue;
            }

            var anonymous = ProxyTargetRules.AllowsAnonymous(policy, target.Host, target.Port, proxy.AllowAnonymous);
            var credential = anonymous ? string.Empty : credentials.GetValueOrDefault(proxy.Id)?
                .FirstOrDefault(item => item.Peer == peer.Peer.Id && item.Link == link.LinkId && item.Target == target)?.Credential;
            if (credential is null)
            {
                continue;
            }

            var serverName = proxy.ServerName.Length > 0 ? proxy.ServerName : host;
            var name = proxy.Name.Trim();
            var offer = new FederationQuicOffer(proxy.Id, name, host, proxy.Port, proxy.Path, serverName,
                pin, credential, anonymous, proxy.UpdatedUtc);
            offers.Add(offer);
        }

        return [.. offers];
    }
}
