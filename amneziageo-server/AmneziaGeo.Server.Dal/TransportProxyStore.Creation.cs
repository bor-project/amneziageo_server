using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

internal sealed class ProxyCreateRequestEntity
{
    public Guid RequestId { get; set; }
    public long ProxyId { get; set; }
}

public sealed partial class TransportProxyStore
{
    /// <summary>
    /// Finds the proxy created by a previous request.
    /// </summary>
    public Task<TransportProxyEntity?> FindCreatedAsync(Guid requestId, CancellationToken ct)
    {
        var requests = _db.Set<ProxyCreateRequestEntity>().Where(request => request.RequestId == requestId);
        var proxies = from request in requests
            join proxy in _db.TransportProxies.AsNoTracking() on request.ProxyId equals proxy.Id
            select proxy;
        return proxies.SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// Creates a proxy and its initial token in the same transaction.
    /// </summary>
    public Task<(TransportProxyEntity Proxy, MintedProxyToken? InitialToken, bool Repeated)> CreateAsync(
        TransportProxyEntity draft,
        Guid requestId,
        string? tokenName,
        CancellationToken ct) => _db.AloneAsync(async () =>
    {
        var held = await FindCreatedAsync(requestId, ct).ConfigureAwait(false);
        if (held is not null)
        {
            return (held, (MintedProxyToken?)null, true);
        }

        if (requestId == Guid.Empty || tokenName is not null && (!draft.Hosted || !ValidTokenName(tokenName)))
        {
            throw new ArgumentException("Invalid proxy creation request.");
        }

        var proxy = await SaveSettingsAsync(0, draft, ct).ConfigureAwait(false);
        var request = new ProxyCreateRequestEntity { RequestId = requestId, ProxyId = proxy.Id };
        _db.Add(request);
        var token = tokenName is null ? null : AddToken(proxy, [], tokenName);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (proxy, token, false);
    }, ct);
}
