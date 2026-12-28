using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Dal;

internal static class PersonalAwgBindings
{
    internal static IQueryable<PersonalProfileEntity> Local(AppDbContext db)
    {
        var servers = db.Set<FederationIdentityEntity>().Select(row => row.ServerId);
        return db.PersonalProfiles.Where(p => p.Protocol == AccessProtocol.Awg && servers.Contains(p.ServerId));
    }

    internal static IQueryable<string> Members(AppDbContext db) =>
        Local(db).Where(p => p.BindingId != null).Select(p => p.BindingId!);

    internal static IQueryable<ClientEntity> Independent(AppDbContext db)
    {
        var personal = Members(db);
        return from client in db.Clients
               let binding = client.Id.ToString()
               where !personal.Contains(binding)
               select client;
    }
}
