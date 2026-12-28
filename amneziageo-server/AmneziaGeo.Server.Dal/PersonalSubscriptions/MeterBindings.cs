using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed record MeterBinding(
    Guid ProfileId,
    Guid DeviceId,
    Guid? PeerId,
    Guid? OriginId,
    long Generation,
    AccessProtocol Protocol,
    string InterfaceId,
    string BindingId);

public static class MeterBindings
{
    public static Task<MeterBinding[]> ListAsync(AppDbContext db, CancellationToken ct)
    {
        var here = db.Set<FederationIdentityEntity>().Select(row => row.ServerId);
        var local = db.PersonalProfiles
            .Where(p => p.Provisioned && p.BindingId != null && here.Contains(p.ServerId))
            .Select(p => new
            {
                p.Id, p.DeviceId, Peer = (Guid?)null, Origin = (Guid?)null,
                p.Generation, p.Protocol, p.InterfaceId, p.BindingId
            });
        var delegated = db.Set<DelegatedProfileEntity>()
            .Where(p => p.Provisioned && p.BindingId != null && here.Contains(p.ServerId))
            .Select(p => new
            {
                p.Id, p.DeviceId, Peer = (Guid?)p.PeerId, Origin = (Guid?)p.OriginId,
                p.Generation, p.Protocol, p.InterfaceId, p.BindingId
            });
        return local.Concat(delegated)
            .Select(p => new MeterBinding(p.Id, p.DeviceId, p.Peer, p.Origin,
                p.Generation, p.Protocol, p.InterfaceId, p.BindingId!))
            .ToArrayAsync(ct);
    }
}
