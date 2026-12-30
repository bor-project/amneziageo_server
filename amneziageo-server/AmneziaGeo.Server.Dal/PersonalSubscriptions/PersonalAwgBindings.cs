using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public static class PersonalAwgBindings
{
    internal static IQueryable<PersonalProfileEntity> Local(AppDbContext db)
    {
        var servers = db.Set<FederationIdentityEntity>().Select(row => row.ServerId);
        return db.PersonalProfiles.Where(p => p.Protocol == AccessProtocol.Awg && servers.Contains(p.ServerId));
    }

    internal static IQueryable<DelegatedProfileEntity> Delegated(AppDbContext db) =>
        db.Set<DelegatedProfileEntity>().Where(p => p.Protocol == AccessProtocol.Awg);

    internal static IQueryable<string> Members(AppDbContext db)
    {
        var delegated = Delegated(db).Where(p => p.BindingId != null).Select(p => p.BindingId!);
        return Local(db).Where(p => p.BindingId != null).Select(p => p.BindingId!).Concat(delegated);
    }

    internal static Task<int> QueueMismatchedTemplatesAsync(AppDbContext db, CancellationToken ct)
    {
        var local = Local(db);
        var mismatched =
            from profile in local
            join client in db.Clients on profile.BindingId equals client.Id.ToString()
            join device in db.PersonalDevices on profile.DeviceId equals device.Id
            join owner in db.PersonalOwners on device.OwnerId equals owner.Id
            where profile.Adopted && profile.Provisioned && profile.Allowed && !profile.Retiring
                && profile.PendingAction == AssignmentAction.Keep && profile.InterfaceId == client.ConfigId.ToString()
                && owner.Enabled && device.Allowed && !device.Revoked && client.TemplateId != owner.TemplateId
            select profile.Id;
        return db.PersonalProfiles.Where(profile => mismatched.Contains(profile.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(profile => profile.PendingAction, AssignmentAction.Update), ct);
    }

    public static IQueryable<ClientEntity> Independent(AppDbContext db)
    {
        var personal = Members(db);
        return from client in db.Clients
               let binding = client.Id.ToString()
               where !personal.Contains(binding)
               select client;
    }
}
