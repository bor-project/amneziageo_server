using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed record FederationReplicaGrant(long ClientId, byte[] TokenHash, byte[] SourceTokenHash);

public sealed record FederationReplicaMintedGrant(long ClientId, string Token);

public sealed record FederationReplica(byte[] TokenHash, string Body);

public sealed partial class FederationStore
{
    public const int MaxReplicaGrants = 16;

    public async Task<FederationReplicaGrant[]> GetReplicaGrantsAsync(Guid peerId, string linkId, CancellationToken ct)
    {
        var grants = await ReplicaGrants(peerId, linkId).AsNoTracking()
            .Join(_db.Clients, grant => grant.ClientId, client => client.Id,
                (grant, client) => new { Grant = grant, client.SubscriptionId })
            .Join(Link(peerId, linkId), item => item.Grant.PeerId, peer => peer.Id,
                (item, peer) => new { item.Grant, item.SubscriptionId, peer.RolesJson })
            .OrderBy(item => item.Grant.ClientId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        return [.. grants
            .Where(item => HasReplicaRole(item.RolesJson, "send") && MatchesSource(item.Grant, item.SubscriptionId))
            .Select(item => new FederationReplicaGrant(item.Grant.ClientId, item.Grant.TokenHash, item.Grant.SourceTokenHash))];
    }

    public Task<FederationReplicaMintedGrant[]?> SetReplicaGrantsAsync(
        Guid peerId, string linkId, IReadOnlyCollection<long> clientIds, IReadOnlyCollection<long> expectedClientIds,
        CancellationToken ct) =>
        _db.AloneAsync<FederationReplicaMintedGrant[]?>(
            async () =>
            {
                if (clientIds.Count > MaxReplicaGrants || clientIds.Distinct().Count() != clientIds.Count
                    || !await HasReplicaRoleAsync(peerId, linkId, "send", ct).ConfigureAwait(false))
                {
                    return null;
                }

                var current = await GetReplicaGrantsAsync(peerId, linkId, ct).ConfigureAwait(false);
                var existing = current.Select(grant => grant.ClientId).ToHashSet();
                if (existing.Count != expectedClientIds.Count || !existing.SetEquals(expectedClientIds))
                {
                    return null;
                }

                var sources = await _db.Clients.AsNoTracking()
                    .Where(client => clientIds.Contains(client.Id) && client.SubscriptionId != "")
                    .Select(client => new { client.Id, client.SubscriptionId })
                    .OrderBy(client => client.Id)
                    .ToArrayAsync(ct).ConfigureAwait(false);
                if (sources.Length != clientIds.Count)
                {
                    return null;
                }

                var grants = ReplicaGrants(peerId, linkId);
                var kept = clientIds.Where(existing.Contains).ToArray();
                await grants.Where(grant => !kept.Contains(grant.ClientId))
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);

                var minted = new List<FederationReplicaMintedGrant>();
                var added = new List<FederationReplicaGrantEntity>();
                foreach (var source in sources.Where(source => !kept.Contains(source.Id)))
                {
                    var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
                    minted.Add(new FederationReplicaMintedGrant(source.Id, token));
                    added.Add(new FederationReplicaGrantEntity
                    {
                        PeerId = peerId,
                        LinkId = linkId,
                        ClientId = source.Id,
                        SourceTokenHash = RefreshTokenStore.Fingerprint(source.SubscriptionId),
                        TokenHash = RefreshTokenStore.Fingerprint(token),
                    });
                }

                await AddReplicaRowsAsync(added, ct).ConfigureAwait(false);
                return [.. minted];
            },
            ct);

    public Task<long> ReserveReplicaRevisionAsync(Guid peerId, string linkId, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                var link = Link(peerId, linkId).Where(row => row.ReplicaSendRevision < long.MaxValue);
                var changed = await link.ExecuteUpdateAsync(
                    setters => setters.SetProperty(row => row.ReplicaSendRevision, row => row.ReplicaSendRevision + 1), ct)
                    .ConfigureAwait(false);
                return changed == 0 ? 0 : await link.Select(row => row.ReplicaSendRevision).SingleAsync(ct).ConfigureAwait(false);
            },
            ct);

    public Task<bool> ReceiveReplicasAsync(Guid peerId, string linkId, long revision, DateTimeOffset now,
        IReadOnlyList<FederationReplica>? replicas, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                if (replicas is { Count: > 0 } && (!ValidReplicaSet(replicas)
                    || !await HasReplicaRoleAsync(peerId, linkId, "receive", ct).ConfigureAwait(false)))
                {
                    return false;
                }

                var changed = await Link(peerId, linkId).Where(row => row.ReplicaReceiveRevision < revision)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ReplicaReceiveRevision, revision), ct)
                    .ConfigureAwait(false);
                if (changed != 1)
                {
                    return false;
                }

                await ReplicaRows(peerId, linkId).ExecuteDeleteAsync(ct).ConfigureAwait(false);
                await AddReplicaRowsAsync((replicas ?? []).Select(replica => new FederationReplicaEntity
                {
                    PeerId = peerId,
                    LinkId = linkId,
                    TokenHash = replica.TokenHash,
                    Body = replica.Body,
                    ReceivedUtc = now.UtcDateTime,
                }).ToArray(), ct).ConfigureAwait(false);
                return true;
            },
            ct);

    public Task ClearReplicasAsync(Guid peerId, string linkId, DateTimeOffset started, CancellationToken ct) =>
        ReplicaRows(peerId, linkId).Where(row => row.ReceivedUtc <= started.UtcDateTime).ExecuteDeleteAsync(ct);

    public Task PruneReplicasAsync(DateTimeOffset cutoff, CancellationToken ct) =>
        _db.Set<FederationReplicaEntity>().Where(row => row.ReceivedUtc < cutoff.UtcDateTime).ExecuteDeleteAsync(ct);

    public async Task<FederationReplica?> FindReplicaAsync(byte[] tokenHash, DateTimeOffset cutoff, CancellationToken ct)
    {
        var rows = await _db.Set<FederationReplicaEntity>().AsNoTracking()
            .Where(row => row.TokenHash == tokenHash && row.ReceivedUtc >= cutoff.UtcDateTime)
            .Join(_db.Set<FederationPeerEntity>().Where(peer => peer.LinkId != null && peer.PeerKey != null),
                row => new { Id = row.PeerId, LinkId = (string?)row.LinkId }, peer => new { peer.Id, peer.LinkId },
                (row, peer) => new { row.Body, peer.RolesJson })
            .ToArrayAsync(ct).ConfigureAwait(false);
        var allowed = rows.Where(row => HasReplicaRole(row.RolesJson, "receive")).Take(2).ToArray();
        return allowed.Length == 1 ? new FederationReplica(tokenHash, allowed[0].Body) : null;
    }

    private IQueryable<FederationReplicaEntity> ReplicaRows(Guid peerId, string linkId) =>
        _db.Set<FederationReplicaEntity>().Where(row => row.PeerId == peerId && row.LinkId == linkId);

    private IQueryable<FederationReplicaGrantEntity> ReplicaGrants(Guid peerId, string linkId) =>
        _db.Set<FederationReplicaGrantEntity>().Where(row => row.PeerId == peerId && row.LinkId == linkId);

    private async Task<bool> HasReplicaRoleAsync(Guid peerId, string linkId, string direction, CancellationToken ct)
    {
        var roles = await Link(peerId, linkId).Select(peer => peer.RolesJson).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return roles is not null && HasReplicaRole(roles, direction);
    }

    private static bool HasReplicaRole(string rolesJson, string direction)
    {
        using var roles = JsonDocument.Parse(rolesJson);
        return roles.RootElement.ValueKind == JsonValueKind.Array
            && roles.RootElement.EnumerateArray().Any(role => role.ValueKind == JsonValueKind.Object
                && role.TryGetProperty("role", out var name) && name.ValueKind == JsonValueKind.String
                && name.ValueEquals("subscriptions")
                && role.TryGetProperty("direction", out var intended) && intended.ValueKind == JsonValueKind.String
                && (intended.ValueEquals(direction) || intended.ValueEquals("both")));
    }

    private static bool MatchesSource(FederationReplicaGrantEntity grant, string sourceToken) =>
        sourceToken.Length != 0 && CryptographicOperations.FixedTimeEquals(grant.SourceTokenHash, RefreshTokenStore.Fingerprint(sourceToken));

    private static bool ValidReplicaSet(IReadOnlyList<FederationReplica> replicas) =>
        replicas.Count <= MaxReplicaGrants
        && replicas.All(replica => replica.TokenHash.Length == TokenBytes && replica.Body.Length > 0)
        && replicas.Select(replica => Convert.ToHexString(replica.TokenHash)).Distinct(StringComparer.Ordinal).Count() == replicas.Count;

    private async Task AddReplicaRowsAsync<T>(IReadOnlyList<T> rows, CancellationToken ct) where T : class
    {
        if (rows.Count == 0)
        {
            return;
        }

        _db.Set<T>().AddRange(rows);
        try
        {
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var row in rows)
            {
                _db.Entry(row).State = EntityState.Detached;
            }
        }
    }
}
