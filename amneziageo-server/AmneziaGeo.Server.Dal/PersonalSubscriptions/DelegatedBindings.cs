using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public static class DelegatedBindings
{
    public static async Task<bool> IsGrantedAsync(
        AppDbContext db,
        DelegatedProfileEntity profile,
        CancellationToken ct)
    {
        var permission =
            from grant in db.Set<InterfaceGrantEntity>()
            join peer in db.Set<FederationPeerEntity>() on grant.PeerId equals peer.Id
            where grant.Id == profile.GrantId && grant.PeerId == profile.PeerId
                && db.Set<FederationIdentityEntity>().Any(local => local.ServerId == profile.ServerId)
                && grant.InterfaceId == profile.InterfaceId && grant.Protocol == profile.Protocol
                && grant.LinkId == profile.LinkId && peer.LinkId == grant.LinkId
                && !peer.Disabled && peer.RemoteBlock == null && peer.PeerKey != null && peer.ExchangeError != "unauthorized"
            select new { peer.RolesJson, peer.PolicyJson, peer.PolicyRevision };
        var row = await permission.SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        var policy = FederationPeerPolicy.Read(row.RolesJson, row.PolicyJson, row.PolicyRevision);
        return policy.Roles.Any(role => role.Role == "amnezia" && role.SendCatalog);
    }
}
