using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Proxies;

internal sealed record LinkedProxyCredential(Guid Peer, string Link, string Credential, ProxyDestination Target);

internal sealed record PackageLinkedProxyPolicy(
    long Id,
    string Key,
    ProxyTargets? Manual,
    ProxyTargets? Effective,
    bool AllowAnonymous);

internal sealed class LinkedProxyCredentials
{
    private readonly FederationStore _federation;
    private readonly TransportProxyStore _proxies;

    /// <summary>
    /// ctor
    /// </summary>
    public LinkedProxyCredentials(FederationStore federation, TransportProxyStore proxies)
    {
        _federation = federation;
        _proxies = proxies;
    }

    internal async Task<IReadOnlyDictionary<long, LinkedProxyCredential[]>> ReadAsync(
        IReadOnlyList<TransportProxyEntity> proxies,
        IReadOnlyDictionary<long, ProxyTargets?> policies,
        CancellationToken ct)
    {
        var result = new Dictionary<long, LinkedProxyCredential[]>();
        var candidates = proxies.Where(proxy => proxy is { IsEnabled: true, Hosted: true, Transport: "quic" }
            && policies.TryGetValue(proxy.Id, out var policy) && policy is { Restricted: true, Local: false })
            .ToArray();
        if (candidates.Length == 0)
        {
            return result;
        }

        var links = await ActiveLinksAsync(ct).ConfigureAwait(false);
        if (links.Length == 0)
        {
            return result;
        }

        var ids = candidates.Select(proxy => proxy.Id).ToArray();
        var grants = await _proxies.ListUdpTargetGrantsAsync(ids, ct).ConfigureAwait(false);
        var byProxy = grants.ToLookup(grant => grant.ProxyId);
        foreach (var proxy in candidates)
        {
            var manual = ProxyTargetRules.Read(proxy.TargetsJson);
            var identity = proxy.Id.ToString(CultureInfo.InvariantCulture);
            var root = new byte[32];
            try
            {
                if (!Convert.TryFromBase64String(proxy.Secret, root, out var length) || length != root.Length)
                {
                    continue;
                }

                var entries = Read(root, identity, manual, policies[proxy.Id], proxy.AllowAnonymous, links, byProxy[proxy.Id]);
                if (entries.Length > 0)
                {
                    result.Add(proxy.Id, entries);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(root);
            }
        }

        return result;
    }

    internal async Task<IReadOnlyDictionary<long, LinkedProxyCredential[]>> ReadPackageAsync(
        IReadOnlyList<PackageLinkedProxyPolicy> proxies,
        ReadOnlyMemory<byte> root,
        CancellationToken ct)
    {
        var result = new Dictionary<long, LinkedProxyCredential[]>();
        if (proxies.Count == 0 || root.Length != 32)
        {
            return result;
        }

        var links = await ActiveLinksAsync(ct).ConfigureAwait(false);
        if (links.Length == 0)
        {
            return result;
        }

        var grants = await _proxies.ListPackageUdpTargetGrantsAsync(ct).ConfigureAwait(false);
        var byProxy = grants.ToLookup(grant => (grant.ProxyId, grant.ProxyKey));
        foreach (var proxy in proxies)
        {
            var identity = string.Create(CultureInfo.InvariantCulture, $"package\n{proxy.Id}\n{proxy.Key}");
            var entries = Read(root.Span, identity, proxy.Manual, proxy.Effective, proxy.AllowAnonymous, links,
                byProxy[(proxy.Id, proxy.Key)]);
            if (entries.Length > 0)
            {
                result.Add(proxy.Id, entries);
            }
        }

        return result;
    }

    private async Task<FederationExchangeState[]> ActiveLinksAsync(CancellationToken ct)
    {
        var states = await _federation.ListExchangeAsync(ct).ConfigureAwait(false);
        return [.. states.Where(FederationProxyOffers.CanSend)];
    }

    private static LinkedProxyCredential[] Read(
        ReadOnlySpan<byte> root,
        string identity,
        ProxyTargets? manual,
        ProxyTargets? policy,
        bool allowAnonymous,
        IReadOnlyList<FederationExchangeState> links,
        IEnumerable<ProxyUdpTargetGrantSource> grants)
    {
        if (!ProxyTargetRules.TryNormalize(policy, out var targets)
            || targets is not { Restricted: true, Local: false })
        {
            return [];
        }

        var imported = grants.Select(grant => (grant.ServerId, grant.Host, grant.Port)).ToHashSet();
        var validManual = ProxyTargetRules.TryNormalize(manual, out var manualTargets);
        var selected = validManual && manualTargets is { Restricted: true, Local: false }
            ? manualTargets.Destinations.Select(target => (target.Host, target.Port)).ToHashSet() : [];
        var protectedTargets = targets.Destinations.Where(target => !(target.AllowAnonymous ?? allowAnonymous)).ToArray();
        if (protectedTargets.Length == 0)
        {
            return [];
        }

        var credentials = new List<LinkedProxyCredential>();
        foreach (var state in links)
        {
            var peerId = state.Peer.Id;
            var link = state.Credentials!.LinkId;
            var address = FederationProtocol.Address(state.Peer.HttpsAddress);
            ProxyTargetRules.TryHost(address?.IdnHost, out var host);
            foreach (var destination in protectedTargets)
            {
                if (!FederationProxyOffers.TryTarget(destination.Host, destination.Port, out var target)
                    || !imported.Contains((peerId, target.Host, target.Port))
                    && (host != target.Host || !selected.Contains((target.Host, target.Port))))
                {
                    continue;
                }

                var credential = Derive(root, identity, peerId, link, target);
                if (ProxyAccess.IsNamedCredential(credential))
                {
                    credentials.Add(new LinkedProxyCredential(peerId, link, credential, target));
                }
            }
        }

        return [.. credentials];
    }

    private static string Derive(
        ReadOnlySpan<byte> root,
        string identity,
        Guid peer,
        string link,
        ProxyDestination target)
    {
        var context = string.Create(CultureInfo.InvariantCulture,
            $"amneziageo-federated-quic-v1\n{identity}\n{peer:D}\n{link}\n{target.Host}\n{target.Port}");
        var body = Encoding.UTF8.GetBytes(context);
        var digest = HMACSHA256.HashData(root, body);
        try
        {
            var id = new Guid(digest.AsSpan(0, 16));
            return id == Guid.Empty ? string.Empty : id.ToString("D");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }
}
