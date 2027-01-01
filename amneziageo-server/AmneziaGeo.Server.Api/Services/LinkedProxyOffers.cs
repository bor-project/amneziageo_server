using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Services;

internal sealed record LinkedProxyOffer(int Priority, ProxyItemV2 Proxy);

internal sealed class LinkedProxyOffers
{
    private readonly FederationStore _store;
    private readonly FederationSync _sync;
    private readonly FederationProxyOffers _offers;
    private readonly TimeProvider _time;
    private static readonly object RequestKey = new();
    private static readonly TimeSpan LookupBudget = TimeSpan.FromMilliseconds(900);
    private readonly IHttpContextAccessor? _http;
    private readonly Resolution _local = new();

    /// <summary>
    /// ctor
    /// </summary>
    public LinkedProxyOffers(
        FederationStore store,
        FederationSync sync,
        FederationProxyOffers offers,
        TimeProvider time,
        IHttpContextAccessor? http = null)
    {
        _store = store;
        _sync = sync;
        _offers = offers;
        _time = time;
        _http = http;
    }

    internal async Task<LinkedProxyOffer[]> ReadAsync(ServerConfig endpoint, CancellationToken ct)
    {
        if (!FederationProxyOffers.TryTarget(endpoint.Host, endpoint.ListenPort, out var target))
        {
            return [];
        }

        var resolution = Current();
        if (resolution.Items.TryGetValue(target, out var found))
        {
            return found;
        }

        resolution.Started ??= _time.GetTimestamp();
        var items = await CollectAsync(target, resolution.Started.Value, ct).ConfigureAwait(false);
        resolution.Items.Add(target, items);
        return items;
    }

    private Resolution Current()
    {
        if (_http?.HttpContext is not { } http)
        {
            return _local;
        }

        if (http.Items.TryGetValue(RequestKey, out var existing) && existing is Resolution current)
        {
            return current;
        }

        var created = new Resolution();
        http.Items[RequestKey] = created;
        return created;
    }

    private async Task<LinkedProxyOffer[]> CollectAsync(
        ProxyDestination target,
        long started,
        CancellationToken ct)
    {
        if (_time.GetElapsedTime(started) >= LookupBudget)
        {
            return [];
        }

        var now = _time.GetUtcNow();
        var states = await _store.ListExchangeAsync(ct).ConfigureAwait(false);
        var hash = LinkedNodesOffer.Target(target.Host, target.Port);
        var candidates = new List<(FederationExchangeState Peer, Uri Address, Dictionary<long, FederationCatalogItem> Items, int Priority)>();
        foreach (var state in states)
        {
            var role = state.Policy.Roles.SingleOrDefault(item => item.Role == FederationProxyOffers.Role);
            if (state.Credentials is null || state.Error == "unauthorized"
                || state.LastSuccessAt is not { } success || success + FederationSync.CacheLifetime <= now
                || FederationProtocol.Address(state.Peer.HttpsAddress) is not { } address
                || role is not { ReceiveCatalog: true }
                || FederationReplicaSync.Direction(state, FederationProxyOffers.Role) is not ("both" or "receive"))
            {
                continue;
            }

            var catalog = _sync.Answer(state).Exchange.Catalogs.SingleOrDefault(item =>
                item is { Role: FederationProxyOffers.Role, Available: true, PublishToClients: true });
            if (catalog is null)
            {
                continue;
            }

            var items = catalog.Items.Where(item => item.Transport == "quic" && item.TargetHashes is { } targets
                && (targets.Contains(hash, StringComparer.Ordinal) || targets.Contains("*", StringComparer.Ordinal)))
                .ToDictionary(FederationProxyOffers.Id);
            if (items.Count > 0)
            {
                candidates.Add((state, address, items, role.ProxyPriority));
            }
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var ordered = candidates.OrderByDescending(candidate => candidate.Priority).ToArray();
        var batches = new LinkedProxyOffer[ordered.Length][];
        var remaining = LookupBudget - _time.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero)
        {
            return [];
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(remaining);
        var options = new ParallelOptions { CancellationToken = limit.Token, MaxDegreeOfParallelism = 4 };
        try
        {
            var indexes = Enumerable.Range(0, ordered.Length);
            await Parallel.ForEachAsync(indexes, options, async (index, token) =>
            {
                var (peer, address, items, priority) = ordered[index];
                var available = await _offers.RequestAsync(peer, identity, address, target, items, token).ConfigureAwait(false);
                batches[index] = [.. available.Select(item => new LinkedProxyOffer(priority, item))];
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Combine(batches);
        }

        var result = Combine(batches);
        return result;
    }

    private static LinkedProxyOffer[] Combine(IEnumerable<LinkedProxyOffer[]?> batches) =>
        [.. batches.OfType<LinkedProxyOffer[]>().SelectMany(batch => batch).Take(128)];

    private sealed class Resolution
    {
        internal long? Started { get; set; }
        internal Dictionary<ProxyDestination, LinkedProxyOffer[]> Items { get; } = new();
    }
}
