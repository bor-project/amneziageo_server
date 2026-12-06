using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed partial class FederationStore
{
    public Task<bool> SetPeerPolicyAsync(Guid peerId, string linkId, FederationPeerPolicy requested, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                var link = Link(peerId, linkId, requested.Revision).Where(row => row.PolicyRevision < long.MaxValue);
                var peer = await link.AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (peer is null || !requested.IsValidFor(peer.RolesJson))
                {
                    return false;
                }

                var original = ReadPolicy(peer);
                var received = RetainCatalogs(peer.ReceivedJson, original, requested);
                var json = JsonSerializer.Serialize(requested.Roles.OrderBy(role => role.Role, StringComparer.Ordinal), FederationPeerPolicy.Json);
                var changed = await link.ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.PolicyJson, json)
                    .SetProperty(row => row.AutomaticRefresh, requested.AutomaticRefresh)
                    .SetProperty(row => row.ReceivedJson, received)
                    .SetProperty(row => row.PolicyRevision, row => row.PolicyRevision + 1), ct).ConfigureAwait(false);
                if (changed != 1)
                {
                    return false;
                }

                await RecoveryTickets(peerId, linkId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                var incoming = requested.Roles.Where(role => role.ReceiveReplicas).Select(role => role.Role).ToArray();
                await ReplicaRows(peerId, linkId).Where(row => !incoming.Contains(row.Role)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await PublicReplicaRows(peerId, linkId).Where(row => !incoming.Contains(row.Role)).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await RetireGrantsAsync(peerId, linkId, original, requested, ct).ConfigureAwait(false);
                return true;
            },
            ct);

    public Task PreserveStandaloneTrustAsync(string role, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                if (role is not ("subscriptions" or "configs"))
                {
                    return;
                }

                var ids = await _db.Database.SqlQueryRaw<Guid>(
                    """
                    SELECT DISTINCT peer.Id AS Value
                    FROM FederationPeers AS peer
                    JOIN FederationPublicationGrants AS grant ON grant.PeerId = peer.Id AND grant.LinkId = peer.LinkId
                    WHERE peer.PolicyRevision = 0 AND peer.PolicyJson IS NULL AND peer.PeerKey IS NOT NULL
                    """).ToArrayAsync(ct).ConfigureAwait(false);
                var peers = await _db.Set<FederationPeerEntity>().AsNoTracking()
                    .Where(peer => ids.Contains(peer.Id)).ToArrayAsync(ct).ConfigureAwait(false);
                foreach (var peer in peers)
                {
                    var current = ReadPolicy(peer);
                    if (!current.Roles.Any(paired => paired.Role == role && paired.SendCatalog))
                    {
                        continue;
                    }

                    var roles = current.Roles.Select(paired => paired.Role == role ? paired with { Trusted = true } : paired);
                    var json = JsonSerializer.Serialize(roles, FederationPeerPolicy.Json);
                    await Link(peer.Id, peer.LinkId!, 0).Where(row => row.PolicyJson == null)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.PolicyJson, json), ct).ConfigureAwait(false);
                }
            },
            ct);

    private async Task RetireGrantsAsync(Guid peerId, string linkId, FederationPeerPolicy original, FederationPeerPolicy policy,
        CancellationToken ct)
    {
        var trusted = policy.Roles.Where(role => role.Trusted).Select(role => role.Role).ToArray();
        if (!trusted.Contains("subscriptions", StringComparer.Ordinal))
        {
            await ReplicaGrants(peerId, linkId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }

        await _db.Set<FederationReplicaSelectionEntity>()
            .Where(item => item.PeerId == peerId && item.LinkId == linkId
                && (item.Role == "configs" || item.Role == "subscriptions") && !trusted.Contains(item.Role))
            .ExecuteDeleteAsync(ct).ConfigureAwait(false);

        if (trusted.Length == 0 && original.Roles.Any(role => role.Trusted)
            && await _db.Database.SqlQueryRaw<int>(
                "SELECT 1 AS Value FROM sqlite_master WHERE type = 'table' AND name = 'FederationPublicationGrants'")
                .AnyAsync(ct).ConfigureAwait(false))
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM FederationPublicationGrants WHERE PeerId = {peerId} AND LinkId = {linkId}", ct).ConfigureAwait(false);
        }
    }

    private static FederationPeerPolicy ReadPolicy(FederationPeerEntity peer) =>
        FederationPeerPolicy.Read(peer.RolesJson, peer.PolicyJson, peer.PolicyRevision, peer.AutomaticRefresh);

    private static string? RetainCatalogs(string? json, FederationPeerPolicy original, FederationPeerPolicy requested)
    {
        if (json is null)
        {
            return null;
        }

        var incoming = requested.Roles.Where(role => role.ReceiveCatalog).Select(role => role.Role).ToHashSet(StringComparer.Ordinal);
        if (original.Roles.All(role => !role.ReceiveCatalog || incoming.Contains(role.Role)))
        {
            return json;
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var kept = document.RootElement.EnumerateArray().Where(catalog => catalog.ValueKind == JsonValueKind.Object
            && catalog.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String
            && incoming.Contains(role.GetString()!));
        return JsonSerializer.Serialize(kept, FederationPeerPolicy.Json);
    }
}
