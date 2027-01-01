using AmneziaGeo.Server.Core.Proxy;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// Describes the source of a proxy UDP destination.
/// </summary>
public sealed record ProxyUdpTargetGrantSource(
    long ProxyId,
    string ProxyKey,
    Guid ServerId,
    string Address,
    string Host,
    int Port,
    bool RequireToken);

/// <summary>
/// Reports a conflicting proxy UDP policy.
/// </summary>
public sealed class ProxyUdpTargetPolicyException : InvalidOperationException
{
    /// <summary>
    /// ctor
    /// </summary>
    public ProxyUdpTargetPolicyException(string code) : base(code)
    {
        Code = code;
    }

    public string Code { get; }
}

internal sealed class ProxyUdpTargetGrantEntity
{
    public long ProxyId { get; set; }
    public required string ProxyKey { get; set; }
    public Guid PeerId { get; set; }
    public required string LinkId { get; set; }
    public required string Host { get; set; }
    public int Port { get; set; }
    public bool RequireToken { get; set; }
}

public sealed partial class TransportProxyStore
{
    private const string TargetUnavailable = "proxy-udp-target-unavailable";
    private const string TargetLimit = "proxy-udp-target-limit";
    private const string PeerChanged = "federation-policy-changed";

    /// <summary>
    /// Checks a proposed grant on an embedded proxy.
    /// </summary>
    public async Task<string?> CheckUdpTargetGrantAsync(
        long proxyId,
        IReadOnlyList<ProxyDestination> targets,
        CancellationToken ct)
    {
        var proxy = await FindAsync(proxyId, ct).ConfigureAwait(false);
        var manual = EmbeddedTargets(proxy);
        return await CheckUdpTargetsAsync(proxyId, string.Empty, manual, targets, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds UDP destinations granted to an embedded proxy.
    /// </summary>
    public Task<string?> AddUdpTargetGrantAsync(
        long proxyId,
        Guid peerId,
        string linkId,
        IReadOnlyList<ProxyDestination> targets,
        CancellationToken ct) => _db.AloneAsync(async () =>
    {
        var proxy = await FindAsync(proxyId, ct).ConfigureAwait(false);
        var manual = EmbeddedTargets(proxy);
        return await AddUdpTargetsAsync(proxyId, string.Empty, manual, peerId, linkId, targets, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>
    /// Checks a proposed grant on a standalone proxy.
    /// </summary>
    public Task<string?> CheckPackageUdpTargetGrantAsync(
        long proxyId,
        string proxyKey,
        ProxyTargets? manual,
        IReadOnlyList<ProxyDestination> targets,
        CancellationToken ct)
    {
        if (!ValidPackageTarget(proxyId, proxyKey, manual))
        {
            return Task.FromResult<string?>(TargetUnavailable);
        }

        return CheckUdpTargetsAsync(proxyId, proxyKey, manual, targets, ct);
    }

    /// <summary>
    /// Adds UDP destinations granted to a standalone proxy.
    /// </summary>
    public Task<string?> AddPackageUdpTargetGrantAsync(
        long proxyId,
        string proxyKey,
        ProxyTargets? manual,
        Guid peerId,
        string linkId,
        IReadOnlyList<ProxyDestination> targets,
        CancellationToken ct)
    {
        if (!ValidPackageTarget(proxyId, proxyKey, manual))
        {
            return Task.FromResult<string?>(TargetUnavailable);
        }

        return _db.AloneAsync(
            () => AddUdpTargetsAsync(proxyId, proxyKey, manual, peerId, linkId, targets, ct), ct);
    }

    /// <summary>
    /// Lists the linked sources of embedded proxy UDP destinations.
    /// </summary>
    public async Task<IReadOnlyList<ProxyUdpTargetGrantSource>> ListUdpTargetGrantsAsync(
        IReadOnlyList<long> proxyIds,
        CancellationToken ct)
    {
        if (proxyIds.Count == 0)
        {
            return [];
        }

        var rows = ActiveUdpTargetGrants().Where(row => row.ProxyKey == string.Empty && proxyIds.Contains(row.ProxyId));
        return await GrantSources(rows).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Lists the linked sources of standalone proxy UDP destinations.
    /// </summary>
    public async Task<IReadOnlyList<ProxyUdpTargetGrantSource>> ListPackageUdpTargetGrantsAsync(CancellationToken ct)
    {
        var rows = ActiveUdpTargetGrants().Where(row => row.ProxyKey != string.Empty);
        return await GrantSources(rows).ToListAsync(ct).ConfigureAwait(false);
    }

    private IQueryable<FederationPeerEntity> ActiveUdpTargetPeers() =>
        _db.Set<FederationPeerEntity>().Where(peer => !peer.Disabled && peer.RemoteBlock == null
            && peer.LinkId != null && peer.PeerKey != null
            && !_db.Set<FederationRevocationEntity>().Any(row => row.PeerId == peer.Id && row.LinkId == peer.LinkId));

    private IQueryable<ProxyUdpTargetGrantEntity> ActiveUdpTargetGrants() =>
        from grant in _db.Set<ProxyUdpTargetGrantEntity>()
        join peer in ActiveUdpTargetPeers() on grant.PeerId equals peer.Id
        where peer.LinkId == grant.LinkId
        select grant;

    private IQueryable<ProxyUdpTargetGrantSource> GrantSources(IQueryable<ProxyUdpTargetGrantEntity> rows) =>
        from grant in rows
        join peer in _db.Set<FederationPeerEntity>() on grant.PeerId equals peer.Id
        orderby grant.ProxyKey, grant.ProxyId, grant.Host, grant.Port, grant.PeerId
        select new ProxyUdpTargetGrantSource(grant.ProxyId, grant.ProxyKey, peer.Id, peer.HttpsAddress, grant.Host, grant.Port, grant.RequireToken);

    private static bool ValidPackageTarget(long proxyId, string proxyKey, ProxyTargets? manual) =>
        proxyId > 0 && !string.IsNullOrWhiteSpace(proxyKey) && proxyKey.Length <= 256
        && manual is { Restricted: true, Local: false };

    private static ProxyTargets? EmbeddedTargets(TransportProxyEntity? proxy) =>
        proxy is { Hosted: true } ? ProxyTargetRules.Read(proxy.TargetsJson) : null;

    private async Task<string?> CheckUdpTargetsAsync(
        long proxyId,
        string proxyKey,
        ProxyTargets? manual,
        IReadOnlyList<ProxyDestination> targets,
        CancellationToken ct)
    {
        var fault = NormalizeUdpGrant(targets, out var added);
        if (fault is not null)
        {
            return fault;
        }

        var linked = await LinkedUdpDestinationsAsync(proxyId, proxyKey, ct).ConfigureAwait(false);
        return await CheckUdpUnionAsync(manual, linked.Concat(added), ct).ConfigureAwait(false);
    }

    private async Task<string?> AddUdpTargetsAsync(
        long proxyId,
        string proxyKey,
        ProxyTargets? manual,
        Guid peerId,
        string linkId,
        IReadOnlyList<ProxyDestination> targets,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(linkId))
        {
            return PeerChanged;
        }

        var active = await ActiveUdpTargetPeers()
            .AnyAsync(peer => peer.Id == peerId && peer.LinkId == linkId, ct).ConfigureAwait(false);
        if (!active)
        {
            return PeerChanged;
        }

        var fault = NormalizeUdpGrant(targets, out var added);
        if (fault is not null)
        {
            return fault;
        }

        var linked = await LinkedUdpDestinationsAsync(proxyId, proxyKey, ct).ConfigureAwait(false);
        fault = await CheckUdpUnionAsync(manual, linked.Concat(added), ct).ConfigureAwait(false);
        if (fault is not null)
        {
            return fault;
        }

        var saved = await _db.Set<ProxyUdpTargetGrantEntity>()
            .Where(row => row.ProxyId == proxyId && row.ProxyKey == proxyKey && row.PeerId == peerId && row.LinkId == linkId)
            .Select(row => new ProxyDestination(row.Host, row.Port)).ToListAsync(ct).ConfigureAwait(false);
        foreach (var target in added.Except(saved))
        {
            _db.Add(new ProxyUdpTargetGrantEntity
            {
                ProxyId = proxyId,
                ProxyKey = proxyKey,
                PeerId = peerId,
                LinkId = linkId,
                Host = target.Host,
                Port = target.Port,
                RequireToken = true,
            });
        }

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> CheckUdpUnionAsync(
        ProxyTargets? manual,
        IEnumerable<ProxyDestination> linked,
        CancellationToken ct)
    {
        if (manual is not { Restricted: true } || !ProxyTargetRules.TryNormalize(manual, out _))
        {
            return TargetUnavailable;
        }

        var local = manual.Local
            ? await LocalUdpDestinationsAsync(ct).ConfigureAwait(false)
            : [];
        return EffectiveUdpTargets(manual, local, linked) == ProxyTargetRules.Denied ? TargetLimit : null;
    }

    private async Task<List<ProxyDestination>> LinkedUdpDestinationsAsync(long proxyId, string proxyKey, CancellationToken ct)
    {
        var rows = ActiveUdpTargetGrants().Where(row => row.ProxyId == proxyId && row.ProxyKey == proxyKey);
        return await rows.Select(row => new ProxyDestination(row.Host, row.Port)).Distinct().ToListAsync(ct).ConfigureAwait(false);
    }

    private static string? NormalizeUdpGrant(IReadOnlyList<ProxyDestination> targets, out HashSet<ProxyDestination> normalized)
    {
        normalized = [];
        if (targets.Count == 0 || targets.Count > 1024)
        {
            return TargetUnavailable;
        }

        foreach (var target in targets)
        {
            if (target is null || target.Port is < 1 or > 65535 || !ProxyTargetRules.TryHost(target.Host, out var host))
            {
                return TargetUnavailable;
            }

            normalized.Add(new ProxyDestination(host, target.Port));
            if (normalized.Count > ProxyTargetRules.Maximum)
            {
                return TargetLimit;
            }
        }

        return null;
    }

    private async Task<IReadOnlyList<ProxyDestination>> LocalUdpDestinationsAsync(CancellationToken ct)
    {
        var store = new ConfigStore(_db);
        var configs = await store.ListAsync(ct).ConfigureAwait(false);
        var local = new List<ProxyDestination>();
        foreach (var config in configs.Where(item => item.IsEnabled))
        {
            var addresses = config.Address.Select(address => address.Split('/')[0]);
            var hosts = new[] { "127.0.0.1", "::1", config.Host }.Concat(addresses);
            foreach (var host in hosts)
            {
                if (ProxyTargetRules.TryHost(host, out var normalized))
                {
                    local.Add(new ProxyDestination(normalized, config.ListenPort));
                }
            }
        }

        return local;
    }

    private static ProxyTargets? EffectiveUdpTargets(
        ProxyTargets? manual,
        IReadOnlyList<ProxyDestination> local,
        IEnumerable<ProxyDestination> linked)
    {
        if (manual is not { Restricted: true })
        {
            return linked.Any() ? ProxyTargetRules.Denied : manual;
        }

        var selected = manual.Local ? local : manual.Destinations;
        var destinations = CombineUdpTargets(selected, linked);
        return destinations ?? ProxyTargetRules.Denied;
    }

    /// <summary>
    /// Combines normalized manual and granted destinations.
    /// </summary>
    public static ProxyTargets? CombineUdpTargets(
        IEnumerable<ProxyDestination> selected,
        IEnumerable<ProxyDestination> linked)
    {
        var hosts = selected.Concat(linked).DistinctBy(target => (target.Host, target.Port));
        var destinations = hosts.Take(ProxyTargetRules.Maximum + 1).ToArray();
        var policy = new ProxyTargets(true, destinations);
        return ProxyTargetRules.TryNormalize(policy, out var normalized) ? normalized : null;
    }

    /// <summary>
    /// Resolves access inherited from active grants for each destination.
    /// </summary>
    public static ProxyDestination[] GrantedDestinations(IEnumerable<ProxyUdpTargetGrantSource> grants) =>
        [.. grants.GroupBy(grant => (grant.Host, grant.Port)).Select(group =>
            new ProxyDestination(group.Key.Host, group.Key.Port)
            {
                AllowAnonymous = group.All(grant => grant.RequireToken) ? false : null,
            })];
}
