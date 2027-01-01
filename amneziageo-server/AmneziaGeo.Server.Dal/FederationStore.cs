using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed record FederationInvitation(string RoleScopeJson, DateTimeOffset ExpiresUtc);

public sealed record FederationPeer(Guid Id, string HttpsAddress, string RolesJson, DateTimeOffset PairedUtc);

public enum FederationAcceptResult
{
    Accepted,
    InvalidInvitation,
    PeerExists,
}

public interface IFederationAccessChanges
{
    Task ReconcileAsync(Guid peerId);
}

public interface IFederationUdpTargetAccessChanges
{
    Task ReconcileAsync();
}

public sealed partial class FederationStore
{
    private const int IdentityRowId = 1;

    private const int TokenBytes = 32;

    private readonly AppDbContext _db;
    private readonly IFederationAccessChanges? _access;
    private readonly IFederationUdpTargetAccessChanges? _udpAccess;

    private readonly TimeProvider _time;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationStore(
        AppDbContext db,
        TimeProvider? time = null,
        IFederationAccessChanges? access = null,
        IFederationUdpTargetAccessChanges? udpAccess = null)
    {
        _db = db;
        _access = access;
        _udpAccess = udpAccess;
        _time = time ?? TimeProvider.System;
    }

    public async Task<Guid> GetIdentityAsync(CancellationToken ct)
    {
        var existing = await ReadIdentityAsync(ct).ConfigureAwait(false);
        if (existing != Guid.Empty)
        {
            return existing;
        }

        return await _db.AloneAsync(
            async () =>
            {
                var current = await ReadIdentityAsync(ct).ConfigureAwait(false);
                if (current != Guid.Empty)
                {
                    return current;
                }

                var created = Guid.NewGuid();
                _db.Set<FederationIdentityEntity>().Add(new FederationIdentityEntity { Id = IdentityRowId, ServerId = created });
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                return created;
            },
            ct).ConfigureAwait(false);
    }

    public Task<string> CreateInvitationAsync(string roleScopeJson, DateTimeOffset expiresAt, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                var now = _time.GetUtcNow().UtcDateTime;
                await _db.Set<FederationInvitationEntity>().Where(invite => invite.ExpiresUtc <= now)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);

                var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenBytes));
                var invite = new FederationInvitationEntity
                {
                    TokenHash = RefreshTokenStore.Fingerprint(token),
                    RoleScopeJson = roleScopeJson,
                    ExpiresUtc = expiresAt.UtcDateTime,
                };
                _db.Set<FederationInvitationEntity>().Add(invite);
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                _db.Entry(invite).State = EntityState.Detached;

                return token;
            },
            ct);

    public async Task<FederationInvitation?> GetInvitationAsync(string token, DateTimeOffset now, CancellationToken ct)
    {
        var invite = await Invitations(token, now).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return invite is null ? null : new FederationInvitation(invite.RoleScopeJson, Utc(invite.ExpiresUtc));
    }

    public async Task<FederationAcceptResult> AcceptInvitationAsync(
        string token,
        Guid peerId,
        string httpsAddress,
        string rolesJson,
        DateTimeOffset now,
        CancellationToken ct,
        FederationCredentials? credentials = null,
        bool publishToClients = false,
        bool activeOnly = false)
    {
        var udpChanged = false;
        var result = await _db.AloneAsync(
            async () =>
            {
                var invite = await Invitations(token, now).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (invite is null || await IsRevokedAsync(peerId, credentials, ct).ConfigureAwait(false))
                {
                    return FederationAcceptResult.InvalidInvitation;
                }

                var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
                if (activeOnly && peer is not null && (peer.Disabled || peer.RemoteBlock is not null))
                {
                    return FederationAcceptResult.InvalidInvitation;
                }

                if (invite.AcceptedPeerId is { } accepted)
                {
                    return accepted == peerId && Matches(peer, httpsAddress, rolesJson) && SameCredentials(peer!, credentials)
                        ? FederationAcceptResult.Accepted
                        : FederationAcceptResult.InvalidInvitation;
                }

                if (peer is not null && (!Matches(peer, httpsAddress, rolesJson) || !CanPair(peer, credentials)))
                {
                    return FederationAcceptResult.PeerExists;
                }

                await Invitations(token, now)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.AcceptedPeerId, (Guid?)peerId), ct).ConfigureAwait(false);
                udpChanged = await SavePairAsync(peer, peerId, httpsAddress, rolesJson, credentials, publishToClients, now, ct).ConfigureAwait(false);
                return FederationAcceptResult.Accepted;
            },
            ct).ConfigureAwait(false);
        if (udpChanged && _udpAccess is not null)
        {
            await _udpAccess.ReconcileAsync().ConfigureAwait(false);
        }

        return result;
    }

    public Task<FederationAcceptResult> AcceptSupplementalInvitationAsync(
        string token,
        Guid peerId,
        string httpsAddress,
        FederationCredentials credentials,
        DateTimeOffset now,
        CancellationToken ct) => _db.AloneAsync(async () =>
    {
        var invite = await Invitations(token, now).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (invite is null || !invite.RoleScopeJson.StartsWith('{')
            || invite.AcceptedPeerId is { } accepted && accepted != peerId
            || await IsRevokedAsync(peerId, credentials, ct).ConfigureAwait(false))
        {
            return FederationAcceptResult.InvalidInvitation;
        }

        var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
        if (peer is not { Disabled: false, RemoteBlock: null } || peer.HttpsAddress != httpsAddress
            || !SameCredentials(peer, credentials))
        {
            return FederationAcceptResult.PeerExists;
        }

        if (invite.AcceptedPeerId is null)
        {
            var acceptedPeer = (Guid?)peerId;
            await Invitations(token, now)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.AcceptedPeerId, acceptedPeer), ct)
                .ConfigureAwait(false);
        }

        return FederationAcceptResult.Accepted;
    }, ct);

    public async Task<bool> AddPeerAsync(Guid peerId, string httpsAddress, string rolesJson, DateTimeOffset now, CancellationToken ct,
        FederationCredentials? credentials = null, bool publishToClients = false)
    {
        var udpChanged = false;
        var result = await _db.AloneAsync(
            async () =>
            {
                if (await IsRevokedAsync(peerId, credentials, ct).ConfigureAwait(false))
                {
                    return false;
                }

                var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
                if (peer is not null && (!Matches(peer, httpsAddress, rolesJson) || !CanPair(peer, credentials)))
                {
                    return false;
                }

                udpChanged = await SavePairAsync(peer, peerId, httpsAddress, rolesJson, credentials, publishToClients, now, ct).ConfigureAwait(false);
                return true;
            },
            ct).ConfigureAwait(false);
        if (udpChanged && _udpAccess is not null)
        {
            await _udpAccess.ReconcileAsync().ConfigureAwait(false);
        }

        return result;
    }

    public async Task<FederationPeer?> FindPeerAsync(Guid peerId, CancellationToken ct)
    {
        var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
        return peer is null ? null : View(peer);
    }

    public async Task<IReadOnlyList<FederationPeer>> ListPeersAsync(CancellationToken ct)
    {
        var peers = await _db.Set<FederationPeerEntity>().AsNoTracking()
            .OrderBy(peer => peer.PairedUtc).ThenBy(peer => peer.Id).ToArrayAsync(ct).ConfigureAwait(false);
        return [.. peers.Select(View)];
    }

    public async Task<bool> RevokePeerAsync(
        Guid peerId,
        CancellationToken ct,
        DateTimeOffset? pairedAt = null)
    {
        var udpChanged = false;
        var saved = await _db.AloneAsync(
            async () =>
            {
                var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
                if (peer is null || pairedAt.HasValue && peer.PairedUtc != pairedAt.Value.UtcDateTime)
                {
                    return false;
                }

                udpChanged = _udpAccess is not null && await AffectsUdpAccessAsync(peer, ct).ConfigureAwait(false);
                if (peer.LinkId is { } id && peer.PeerKey is { } key)
                {
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"INSERT OR IGNORE INTO FederationRevocations (PeerId, LinkId, PeerKey) VALUES ({peerId}, {id}, {key})",
                        ct).ConfigureAwait(false);
                }

                await _db.Set<FederationInvitationEntity>().Where(invite => invite.AcceptedPeerId == peerId)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                var count = await _db.Set<FederationPeerEntity>().Where(peer => peer.Id == peerId)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                return count != 0;
            },
            ct).ConfigureAwait(false);
        if (saved)
        {
            await ReconcileAccessAsync(peerId, udpChanged).ConfigureAwait(false);
        }

        return saved;
    }

    private async Task ReconcileAccessAsync(Guid peerId, bool udpChanged, bool linkedChanged = true)
    {
        try
        {
            if (linkedChanged && _access is not null)
            {
                await _access.ReconcileAsync(peerId).ConfigureAwait(false);
            }
        }
        finally
        {
            if (udpChanged && _udpAccess is not null)
            {
                await _udpAccess.ReconcileAsync().ConfigureAwait(false);
            }
        }
    }

    private Task<Guid> ReadIdentityAsync(CancellationToken ct) =>
        _db.Set<FederationIdentityEntity>().Where(identity => identity.Id == IdentityRowId)
            .Select(identity => identity.ServerId).SingleOrDefaultAsync(ct);

    private IQueryable<FederationInvitationEntity> Invitations(string token, DateTimeOffset now)
    {
        var hash = RefreshTokenStore.Fingerprint(token);
        var expires = now.UtcDateTime;
        return _db.Set<FederationInvitationEntity>().Where(invite => invite.TokenHash == hash && invite.ExpiresUtc > expires);
    }

    private Task<bool> IsRevokedAsync(Guid peerId, FederationCredentials? credentials, CancellationToken ct) =>
        credentials is null ? Task.FromResult(false) : _db.Set<FederationRevocationEntity>()
            .AnyAsync(row => row.PeerId == peerId && row.LinkId == credentials.LinkId, ct);

    private Task<FederationPeerEntity?> FindPeerRowAsync(Guid peerId, CancellationToken ct) =>
        _db.Set<FederationPeerEntity>().AsNoTracking().SingleOrDefaultAsync(peer => peer.Id == peerId, ct);

    private static bool Matches(FederationPeerEntity? peer, string httpsAddress, string rolesJson) =>
        peer is not null
        && string.Equals(peer.HttpsAddress, httpsAddress, StringComparison.Ordinal)
        && string.Equals(peer.RolesJson, rolesJson, StringComparison.Ordinal);

    private static bool CanPair(FederationPeerEntity peer, FederationCredentials? credentials) =>
        peer.LinkId is null && peer.PeerKey is null || SameCredentials(peer, credentials);

    private static bool SameCredentials(FederationPeerEntity peer, FederationCredentials? credentials) =>
        credentials is null
            ? peer.LinkId is null && peer.PeerKey is null
            : peer.LinkId == credentials.LinkId && peer.PeerKey is { } key && key.AsSpan().SequenceEqual(credentials.PeerKey);

    private async Task<bool> SavePairAsync(FederationPeerEntity? peer, Guid peerId, string address, string rolesJson,
        FederationCredentials? credentials, bool publishToClients, DateTimeOffset now, CancellationToken ct)
    {
        if (peer is null)
        {
            var row = new FederationPeerEntity
            {
                Id = peerId,
                HttpsAddress = address,
                RolesJson = rolesJson,
                PolicyJson = publishToClients && credentials is not null ? FederationPeerPolicy.InitialJson(rolesJson) : null,
                PairedUtc = now.UtcDateTime,
                LinkId = credentials?.LinkId,
                PeerKey = credentials?.PeerKey,
            };
            _db.Set<FederationPeerEntity>().Add(row);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            _db.Entry(row).State = EntityState.Detached;
            return row.PolicyJson is not null && PublishesProxy(ReadPolicy(row));
        }

        if (peer.LinkId is null && credentials is not null)
        {
            await _db.Set<FederationPeerEntity>().Where(row => row.Id == peerId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.LinkId, credentials.LinkId)
                    .SetProperty(row => row.PeerKey, credentials.PeerKey), ct).ConfigureAwait(false);
            return !peer.Disabled && peer.RemoteBlock is null && PublishesProxy(ReadPolicy(peer));
        }

        return false;
    }

    private static FederationPeer View(FederationPeerEntity peer) =>
        new(peer.Id, peer.HttpsAddress, peer.RolesJson, Utc(peer.PairedUtc));

    private static DateTimeOffset Utc(DateTime utc) => new(utc, TimeSpan.Zero);
}
