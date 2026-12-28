namespace AmneziaGeo.Server.Dal;

public static class PersonalXrayBindings
{
    public static IQueryable<XrayClientEntity> IndependentClients(AppDbContext db) =>
        db.XrayClients.Where(row => row.PersonalDeviceId == null && row.DelegatedDeviceId == null);

    public static IQueryable<XrayConfigurationEntity> IndependentConfigurations(AppDbContext db) =>
        db.XrayConfigurations.Where(row => row.Client.PersonalDeviceId == null && row.Client.DelegatedDeviceId == null);
}
