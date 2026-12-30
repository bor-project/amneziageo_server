using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public static class ProfileAdmissionRules
{
    public static IQueryable<ProfileAdmissionEntity> Template(AppDbContext db, long? id) =>
        id is null ? db.ProfileAdmissions.Where(row => row.DefaultSlot == 1)
            : db.ProfileAdmissions.Where(row => row.TemplateId == id);

    public static Task RefreshTemplateAsync(
        AppDbContext db,
        long? templateId,
        bool bind,
        bool only,
        CancellationToken ct)
    {
        var peers = db.Clients.Where(row => row.TemplateId == templateId).Select(row => row.Id);
        var profiles = from profile in db.PersonalProfiles
                       join device in db.PersonalDevices on profile.DeviceId equals device.Id
                       join owner in db.PersonalOwners on device.OwnerId equals owner.Id
                       where owner.TemplateId == templateId
                       select profile.Id;
        var affected = db.ProfileAdmissions.Where(row =>
            row.ClientId != null && peers.Contains(row.ClientId.Value) ||
            row.PersonalId != null && profiles.Contains(row.PersonalId.Value) ||
            row.XrayId != null && templateId == null);
        return ClearChangedAsync(affected, bind, only, ct);
    }

    public static Task MoveOwnerAsync(
        AppDbContext db,
        Guid ownerId,
        long? templateId,
        CancellationToken ct)
    {
        var profiles = from profile in db.PersonalProfiles
                       join device in db.PersonalDevices on profile.DeviceId equals device.Id
                       where device.OwnerId == ownerId
                       select profile.Id;
        var affected = db.ProfileAdmissions.Where(row => row.PersonalId != null && profiles.Contains(row.PersonalId.Value));
        return MoveAsync(db, affected, templateId, ct);
    }

    internal static Task MoveClientsAsync(
        AppDbContext db,
        long[] ids,
        long? templateId,
        CancellationToken ct)
    {
        if (ids.Length == 0)
        {
            return Task.CompletedTask;
        }

        var affected = db.ProfileAdmissions.Where(row => row.ClientId != null && ids.Contains(row.ClientId.Value));
        return MoveAsync(db, affected, templateId, ct);
    }

    private static async Task MoveAsync(
        AppDbContext db,
        IQueryable<ProfileAdmissionEntity> affected,
        long? templateId,
        CancellationToken ct)
    {
        var template = await Template(db, templateId).AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
        var bind = template?.BindDevice == true;
        var only = template?.AmneziaGeoOnly == true;
        await ClearChangedAsync(affected, bind, only, ct).ConfigureAwait(false);
    }

    private static Task ClearChangedAsync(
        IQueryable<ProfileAdmissionEntity> affected,
        bool bind,
        bool only,
        CancellationToken ct)
    {
        var revision = Guid.NewGuid();
        var changed = affected.Where(row =>
            row.ActiveFlags != 0 && row.ActiveFlags !=
                ((row.BindDevice ?? bind) ? 1 : 0) + ((row.AmneziaGeoOnly ?? only) ? 2 : 0) ||
            row.DeviceHash != null && !(row.BindDevice ?? bind));
        return changed.ExecuteUpdateAsync(update => update
            .SetProperty(row => row.DeviceHash, row => (row.BindDevice ?? bind) ? row.DeviceHash : null)
            .SetProperty(row => row.XrayDeviceHash, row => (row.BindDevice ?? bind) ? row.XrayDeviceHash : null)
            .SetProperty(row => row.ProtectedSecret, (string?)null)
            .SetProperty(row => row.ActiveFlags, 0)
            .SetProperty(row => row.Revision, revision), ct);
    }
}
