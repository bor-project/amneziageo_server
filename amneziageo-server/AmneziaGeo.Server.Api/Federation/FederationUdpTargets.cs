using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

/// <summary>
/// Describes the linked source of a proxy UDP destination.
/// </summary>
public sealed record UdpTargetSource(Guid ServerId, string Address, string Host, int Port, bool RequireToken)
{
    internal static UdpTargetSource Of(
        ProxyUdpTargetGrantSource grant,
        ProxyTargets? targets,
        bool fallback)
    {
        var anonymous = ProxyTargetRules.AllowsAnonymous(targets, grant.Host, grant.Port, fallback);
        return new UdpTargetSource(grant.ServerId, grant.Address, grant.Host, grant.Port, !anonymous);
    }
}

internal sealed record UdpProxyChoice(long Id, string Name, UdpTargetSource[]? UdpTargetGrants = null);

internal sealed class FederationUdpTargets : IFederationUdpTargets
{
    private const string Unavailable = "proxy-udp-target-unavailable";
    private readonly AppDbContext _db;
    private readonly TransportProxyStore _store;
    private readonly ComponentRuntime _components;
    private readonly LocalComponents _local;
    private readonly PackageUdpTargets _package;
    private readonly FederationUdpTargetRuntime _runtime;
    private readonly ILogger<FederationUdpTargets> _logger;
    private PackageUdpChoice? _checkedPackage;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationUdpTargets(
        AppDbContext db,
        TransportProxyStore store,
        ComponentRuntime components,
        LocalComponents local,
        PackageUdpTargets package,
        FederationUdpTargetRuntime runtime,
        ILogger<FederationUdpTargets> logger)
    {
        _db = db;
        _store = store;
        _components = components;
        _local = local;
        _package = package;
        _runtime = runtime;
        _logger = logger;
    }

    public async Task<ProxyDestination[]?> OfferAsync(long[] interfaceIds, CancellationToken ct)
    {
        var ids = interfaceIds.Distinct().ToArray();
        if (!_local.Roles.Amnezia || ids.Length != interfaceIds.Length)
        {
            return null;
        }

        var endpoints = await _db.Configs.AsNoTracking()
            .Where(item => ids.Contains(item.Id) && item.IsEnabled && !item.UdpPrivate)
            .Select(item => new { item.Host, item.ListenPort })
            .ToArrayAsync(ct).ConfigureAwait(false);
        if (endpoints.Length != ids.Length)
        {
            return null;
        }

        var destinations = new List<ProxyDestination>(endpoints.Length);
        foreach (var endpoint in endpoints)
        {
            var publicHost = FederationCatalogContract.Host(endpoint.Host);
            if (!ProxyTargetRules.TryHost(publicHost, out var host) || !FederationCatalogContract.Port(endpoint.ListenPort))
            {
                return null;
            }

            destinations.Add(new ProxyDestination(host, endpoint.ListenPort));
        }

        var selected = new ProxyTargets(true, destinations);
        return ProxyTargetRules.TryNormalize(selected, out var policy) && policy is not null ? [.. policy.Destinations] : null;
    }

    public async Task<string?> CheckAsync(long proxyId, ProxyDestination[] targets, CancellationToken ct)
    {
        if (proxyId > 0)
        {
            return _components.EmbeddedProxy
                ? await _store.CheckUdpTargetGrantAsync(proxyId, targets, ct).ConfigureAwait(false)
                : Unavailable;
        }

        var package = await PackageChoiceAsync(proxyId, ct).ConfigureAwait(false);
        _checkedPackage = package;
        return package is null ? Unavailable
            : await _store.CheckPackageUdpTargetGrantAsync(package.Id, package.Key, package.Manual, targets, ct)
                .ConfigureAwait(false);
    }

    public async Task<string?> GrantAsync(
        long proxyId,
        Guid peerId,
        string linkId,
        ProxyDestination[] targets,
        CancellationToken ct)
    {
        var failure = await SaveGrantAsync(proxyId, peerId, linkId, targets, ct).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        try
        {
            await _runtime.ReconcileAsync().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.Net.Sockets.SocketException)
        {
            _logger.LogWarning(ex, "The invited UDP destinations could not be applied to the proxy {ProxyId}", proxyId);
            return "proxy-udp-target-apply";
        }
    }

    internal async Task<UdpProxyChoice[]> ChoicesAsync(CancellationToken ct)
    {
        if (!_components.EmbeddedProxy)
        {
            return await PackageChoicesAsync(ct).ConfigureAwait(false);
        }

        var proxies = await _store.ListAsync(ct).ConfigureAwait(false);
        return [.. proxies.Where(proxy => proxy is { IsEnabled: true, Hosted: true }
            && ProxyTargetRules.Read(proxy.TargetsJson) is { Restricted: true })
            .Select(proxy => new UdpProxyChoice(proxy.Id, proxy.Name))];
    }

    internal async Task<UdpProxyChoice[]> PackageChoicesAsync(CancellationToken ct)
    {
        var choices = await _package.ChoicesAsync(ct).ConfigureAwait(false);
        if (choices.Length == 0)
        {
            return [];
        }

        var grants = await _store.ListPackageUdpTargetGrantsAsync(ct).ConfigureAwait(false);
        var byProxy = grants.ToLookup(grant => (grant.ProxyId, grant.ProxyKey));
        return [.. choices.Select(item =>
        {
            var sources = byProxy[(item.Id, item.Key)];
            var imported = TransportProxyStore.GrantedDestinations(sources);
            var effective = TransportProxyStore.CombineUdpTargets(item.Manual.Destinations, imported) ?? ProxyTargetRules.Denied;
            var linked = sources.Select(grant => UdpTargetSource.Of(grant, effective, item.AllowAnonymous));
            return new UdpProxyChoice(-item.Id, item.Name, [.. linked]);
        })];
    }

    internal string ProxyKind => _components.EmbeddedProxy ? "local" : "package";

    private async Task<string?> SaveGrantAsync(
        long proxyId,
        Guid peerId,
        string linkId,
        ProxyDestination[] targets,
        CancellationToken ct)
    {
        if (proxyId > 0)
        {
            return _components.EmbeddedProxy
                ? await _store.AddUdpTargetGrantAsync(proxyId, peerId, linkId, targets, ct).ConfigureAwait(false)
                : Unavailable;
        }

        var package = await PackageChoiceAsync(proxyId, ct).ConfigureAwait(false);
        return package is not null && _checkedPackage?.Key == package.Key
            ? await _store.AddPackageUdpTargetGrantAsync(package.Id, package.Key, package.Manual, peerId, linkId, targets, ct)
                .ConfigureAwait(false)
            : Unavailable;
    }

    private async Task<PackageUdpChoice?> PackageChoiceAsync(long proxyId, CancellationToken ct)
    {
        if (_components.EmbeddedProxy || proxyId is >= 0 or long.MinValue)
        {
            return null;
        }

        var choices = await _package.ChoicesAsync(ct).ConfigureAwait(false);
        return choices.SingleOrDefault(item => item.Id == -proxyId);
    }
}

internal sealed class FederationUdpTargetRuntime : IFederationUdpTargetAccessChanges
{
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IServiceScopeFactory _scopes;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationUdpTargetRuntime(IHostApplicationLifetime lifetime, IServiceScopeFactory scopes)
    {
        _lifetime = lifetime;
        _scopes = scopes;
    }

    public async Task ReconcileAsync()
    {
        var scope = _scopes.CreateAsyncScope();
        await using var disposal = scope.ConfigureAwait(false);
        var services = scope.ServiceProvider;
        var ct = _lifetime.ApplicationStopping;
        var package = services.GetRequiredService<PackageUdpTargets>();
        await package.PublishAsync(ct).ConfigureAwait(false);
        var quic = services.GetRequiredService<PackageLinkedQuicPublisher>();
        await quic.PublishAsync(ct).ConfigureAwait(false);
        var components = services.GetRequiredService<ComponentRuntime>();
        if (components.EmbeddedProxy)
        {
            var runtime = services.GetRequiredService<ServiceServer>();
            await runtime.SettleAsync(ct).ConfigureAwait(false);
        }

        services.GetService<FederationChanges>()?.Publish("proxy");
        services.GetService<SubscriptionChanges>()?.Published();
    }
}
