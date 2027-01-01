using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed record FederationLinkState(bool Enabled, string Status, DateTimeOffset? CheckedAt);

public sealed record FederationProbeTarget(Guid PeerId, string Address, FederationCredentials Credentials, long Revision, bool Consumer);

public sealed partial class FederationStore
{
    private static FederationLinkState LinkState(FederationPeerEntity row) =>
        new(!row.Disabled, row.RemoteBlock == "revoked" ? "revoked" : row.Disabled ? "disabled"
            : row.RemoteBlock ?? row.CheckResult ?? (row.LinkId is null || row.PeerKey is null ? "unsupported" : "pending"),
            row.CheckedUtc is { } at ? Utc(at) : null);

    private IQueryable<FederationPeerEntity> ConsumerLinks() =>
        _db.Set<FederationPeerEntity>().FromSqlRaw("""
            SELECT p.* FROM FederationPeers AS p
            WHERE p.Disabled = 0 AND p.PeerKey IS NOT NULL AND p.LinkId IS NOT NULL
              AND EXISTS (
                  SELECT 1 FROM json_each(p.RolesJson) AS r
                  WHERE json_extract(r.value, '$.role') IN ('amnezia', 'subscriptions', 'updates', 'proxy')
                    AND json_extract(r.value, '$.direction') IN ('receive', 'both')
                    AND NOT EXISTS (
                        SELECT 1 FROM json_each(p.PolicyJson) AS settings
                        WHERE json_extract(settings.value, '$.role') = json_extract(r.value, '$.role')
                          AND json_extract(settings.value, '$.receiveEnabled') = 0))
            """);

    private IQueryable<FederationPeerEntity> UdpTargetLinks() =>
        _db.Set<FederationPeerEntity>().Where(row => !row.Disabled && row.PeerKey != null && row.LinkId != null
            && _db.Set<ProxyUdpTargetGrantEntity>().Any(grant => grant.PeerId == row.Id && grant.LinkId == row.LinkId));

    private IQueryable<FederationPeerEntity> ProxyPublicationLinks() =>
        _db.Set<FederationPeerEntity>().FromSqlRaw("""
            SELECT p.* FROM FederationPeers AS p
            WHERE p.Disabled = 0 AND p.PeerKey IS NOT NULL AND p.LinkId IS NOT NULL
              AND EXISTS (
                  SELECT 1 FROM json_each(p.PolicyJson) AS settings
                  WHERE json_extract(settings.value, '$.role') = 'proxy'
                    AND json_extract(settings.value, '$.sendCatalog') = 1
                    AND json_extract(settings.value, '$.publishToClients') = 1)
            """);

    private Task<bool> AffectsUdpAccessAsync(FederationPeerEntity peer, CancellationToken ct) =>
        peer.LinkId is not null && PublishesProxy(ReadPolicy(peer))
            ? Task.FromResult(true) : HasUdpTargetsAsync(peer.Id, peer.LinkId, ct);

    private Task<bool> HasUdpTargetsAsync(Guid peerId, string? linkId, CancellationToken ct) =>
        linkId is null ? Task.FromResult(false) : _db.Set<ProxyUdpTargetGrantEntity>()
            .AnyAsync(grant => grant.PeerId == peerId && grant.LinkId == linkId, ct);

    public Task<Guid[]> DueChecksAsync(DateTimeOffset cutoff, int limit, CancellationToken ct)
    {
        var checks = ConsumerLinks().Union(UdpTargetLinks()).Union(ProxyPublicationLinks());
        return checks.Where(row => row.RemoteBlock != "revoked" && (row.CheckedUtc == null || row.CheckedUtc <= cutoff.UtcDateTime))
            .OrderBy(row => row.CheckedUtc).ThenBy(row => row.Id).Take(limit).Select(row => row.Id).ToArrayAsync(ct);
    }

    public async Task<FederationProbeTarget?> ProbeTargetAsync(Guid peerId, CancellationToken ct)
    {
        var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
        if (peer is not { Disabled: false, RemoteBlock: not "revoked", LinkId: { } id, PeerKey: { } key })
        {
            return null;
        }

        var consumer = ReadPolicy(peer).AutomaticRefresh || await AffectsUdpAccessAsync(peer, ct).ConfigureAwait(false);
        var credentials = new FederationCredentials(id, key);
        return new FederationProbeTarget(peerId, peer.HttpsAddress, credentials, peer.PolicyRevision, consumer);
    }

    public async Task<(byte[] Key, string Status)?> ProbeReplyAsync(Guid peerId, string linkId, CancellationToken ct)
    {
        var row = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
        if (row?.LinkId == linkId && row.PeerKey is { } key)
        {
            return (key, row.RemoteBlock == "revoked" ? "revoked" : row.Disabled ? "disabled" : "online");
        }

        var retired = await _db.Set<FederationRevocationEntity>().AsNoTracking()
            .SingleOrDefaultAsync(item => item.PeerId == peerId && item.LinkId == linkId, ct).ConfigureAwait(false);
        return retired is null ? null : (retired.PeerKey, "revoked");
    }

    public async Task<bool> SetEnabledAsync(
        Guid peerId,
        DateTimeOffset pairedAt,
        bool enabled,
        CancellationToken ct)
    {
        var accessChanged = false;
        var udpChanged = false;
        var saved = await _db.AloneAsync(async () =>
        {
            var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
            if (peer is null || peer.PairedUtc != pairedAt.UtcDateTime || peer.RemoteBlock == "revoked")
            {
                return false;
            }

            var hasUdpTargets = await HasUdpTargetsAsync(peerId, peer.LinkId, ct).ConfigureAwait(false);
            if (enabled && !hasUdpTargets && (peer.RolesJson != "[]" || peer.LinkId is null)
                && !ReadPolicy(peer).Roles.Any(role => role.ReceiveCatalog || role.SendCatalog))
            {
                return false;
            }

            if (peer.Disabled != enabled)
            {
                return true;
            }

            await _db.Set<FederationPeerEntity>().Where(row => row.Id == peerId).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Disabled, !enabled)
                .SetProperty(row => row.CheckResult, (string?)null)
                .SetProperty(row => row.CheckedUtc, (DateTime?)null), ct).ConfigureAwait(false);
            accessChanged = true;
            udpChanged = hasUdpTargets || PublishesProxy(ReadPolicy(peer));
            await ResetLinkDataAsync(peerId, peer.LinkId, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        if (saved && accessChanged)
        {
            await ReconcileAccessAsync(peerId, udpChanged).ConfigureAwait(false);
        }

        return saved;
    }

    public async Task<bool> SaveCheckAsync(
        FederationProbeTarget target,
        string result,
        DateTimeOffset started,
        CancellationToken ct)
    {
        var accessChanged = false;
        var udpChanged = false;
        var saved = await _db.AloneAsync(async () =>
        {
            var peer = await FindPeerRowAsync(target.PeerId, ct).ConfigureAwait(false);
            if (peer is null || peer.Disabled || peer.RemoteBlock == "revoked" || peer.LinkId != target.Credentials.LinkId
                || peer.PolicyRevision != target.Revision || peer.CheckedUtc > started.UtcDateTime)
            {
                return false;
            }

            var block = result switch
            {
                "revoked" => "revoked",
                "disabled" => "remote-disabled",
                "online" => null,
                "offline" or "unsupported" => peer.RemoteBlock,
                _ => throw new ArgumentOutOfRangeException(nameof(result)),
            };
            await _db.Set<FederationPeerEntity>().Where(row => row.Id == target.PeerId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CheckResult, result)
                    .SetProperty(row => row.CheckedUtc, started.UtcDateTime)
                    .SetProperty(row => row.RemoteBlock, block), ct).ConfigureAwait(false);
            if (block != peer.RemoteBlock)
            {
                accessChanged = true;
                udpChanged = _udpAccess is not null && await AffectsUdpAccessAsync(peer, ct).ConfigureAwait(false);
                await ResetLinkDataAsync(peer.Id, peer.LinkId, ct).ConfigureAwait(false);
            }

            return true;
        }, ct).ConfigureAwait(false);
        if (saved && accessChanged)
        {
            await ReconcileAccessAsync(target.PeerId, udpChanged).ConfigureAwait(false);
        }

        return saved;
    }

    private async Task ResetLinkDataAsync(Guid peerId, string? linkId, CancellationToken ct)
    {
        await _db.Set<FederationPeerEntity>().Where(row => row.Id == peerId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.PolicyRevision, row => row.PolicyRevision + 1)
                .SetProperty(row => row.ServicesJson, (string?)null)
                .SetProperty(row => row.LastAttemptUtc, (DateTime?)null)
                .SetProperty(row => row.LastSuccessUtc, (DateTime?)null)
                .SetProperty(row => row.ExchangeError, (string?)null)
                .SetProperty(row => row.ReceivedJson, (string?)null), ct).ConfigureAwait(false);
        if (linkId is not null)
        {
            await RecoveryTickets(peerId, linkId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await ReplicaRows(peerId, linkId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
            await PublicReplicaRows(peerId, linkId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }
}
