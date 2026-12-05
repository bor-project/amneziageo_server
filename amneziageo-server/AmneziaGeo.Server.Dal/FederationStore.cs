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

public sealed class FederationStore
{
    private const int IdentityRowId = 1;

    private const int TokenBytes = 32;

    private readonly AppDbContext _db;

    private readonly TimeProvider _time;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationStore(AppDbContext db, TimeProvider? time = null)
    {
        _db = db;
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

    public Task<FederationAcceptResult> AcceptInvitationAsync(
        string token, Guid peerId, string httpsAddress, string rolesJson, DateTimeOffset now, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                var invite = await Invitations(token, now).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (invite is null)
                {
                    return FederationAcceptResult.InvalidInvitation;
                }

                var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
                if (invite.AcceptedPeerId is { } accepted)
                {
                    return accepted == peerId && Matches(peer, httpsAddress, rolesJson)
                        ? FederationAcceptResult.Accepted
                        : FederationAcceptResult.InvalidInvitation;
                }

                if (peer is not null && !Matches(peer, httpsAddress, rolesJson))
                {
                    return FederationAcceptResult.PeerExists;
                }

                await Invitations(token, now)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.AcceptedPeerId, (Guid?)peerId), ct).ConfigureAwait(false);
                if (peer is null)
                {
                    await InsertPeerAsync(peerId, httpsAddress, rolesJson, now, ct).ConfigureAwait(false);
                }

                return FederationAcceptResult.Accepted;
            },
            ct);

    public Task<bool> AddPeerAsync(Guid peerId, string httpsAddress, string rolesJson, DateTimeOffset now, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                var peer = await FindPeerRowAsync(peerId, ct).ConfigureAwait(false);
                if (peer is not null)
                {
                    return Matches(peer, httpsAddress, rolesJson);
                }

                await InsertPeerAsync(peerId, httpsAddress, rolesJson, now, ct).ConfigureAwait(false);
                return true;
            },
            ct);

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

    public Task<bool> RevokePeerAsync(Guid peerId, CancellationToken ct) =>
        _db.AloneAsync(
            async () =>
            {
                await _db.Set<FederationInvitationEntity>().Where(invite => invite.AcceptedPeerId == peerId)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                var count = await _db.Set<FederationPeerEntity>().Where(peer => peer.Id == peerId)
                    .ExecuteDeleteAsync(ct).ConfigureAwait(false);
                return count != 0;
            },
            ct);

    private Task<Guid> ReadIdentityAsync(CancellationToken ct) =>
        _db.Set<FederationIdentityEntity>().Where(identity => identity.Id == IdentityRowId)
            .Select(identity => identity.ServerId).SingleOrDefaultAsync(ct);

    private IQueryable<FederationInvitationEntity> Invitations(string token, DateTimeOffset now)
    {
        var hash = RefreshTokenStore.Fingerprint(token);
        var expires = now.UtcDateTime;
        return _db.Set<FederationInvitationEntity>().Where(invite => invite.TokenHash == hash && invite.ExpiresUtc > expires);
    }

    private Task<FederationPeerEntity?> FindPeerRowAsync(Guid peerId, CancellationToken ct) =>
        _db.Set<FederationPeerEntity>().AsNoTracking().SingleOrDefaultAsync(peer => peer.Id == peerId, ct);

    private static bool Matches(FederationPeerEntity? peer, string httpsAddress, string rolesJson) =>
        peer is not null
        && string.Equals(peer.HttpsAddress, httpsAddress, StringComparison.Ordinal)
        && string.Equals(peer.RolesJson, rolesJson, StringComparison.Ordinal);

    private async Task InsertPeerAsync(Guid peerId, string httpsAddress, string rolesJson, DateTimeOffset now, CancellationToken ct)
    {
        var peer = new FederationPeerEntity { Id = peerId, HttpsAddress = httpsAddress, RolesJson = rolesJson, PairedUtc = now.UtcDateTime };
        _db.Set<FederationPeerEntity>().Add(peer);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _db.Entry(peer).State = EntityState.Detached;
    }

    private static FederationPeer View(FederationPeerEntity peer) =>
        new(peer.Id, peer.HttpsAddress, peer.RolesJson, Utc(peer.PairedUtc));

    private static DateTimeOffset Utc(DateTime utc) => new(utc, TimeSpan.Zero);
}
