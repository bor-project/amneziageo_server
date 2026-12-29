using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Traffic;

internal static class TrafficCollection
{
    internal static async Task RecordAsync(
        AppDbContext db,
        IReadOnlyList<PersonalMeterReading> readings,
        CancellationToken ct)
    {
        if (readings.Count == 0)
        {
            return;
        }

        var ids = readings.Select(r => r.ProfileId).Distinct().ToArray();
        var dates = readings.Select(r => TrafficHistory.Day(r.SampledAt)).Distinct().ToArray();
        var accounts = await db.Set<ProfileTrafficEntity>().Where(a => ids.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id, ct).ConfigureAwait(false);
        var days = await db.Set<ProfileDayEntity>().Where(d => ids.Contains(d.ProfileId) && dates.Contains(d.Day))
            .ToDictionaryAsync(d => (d.ProfileId, d.Day), ct).ConfigureAwait(false);
        var local = await (from p in db.PersonalProfiles.AsNoTracking()
                           join device in db.PersonalDevices on p.DeviceId equals device.Id
                           where ids.Contains(p.Id) && p.Provisioned && p.RemoteGrantId == null
                           select new { Profile = p, Device = device })
            .ToDictionaryAsync(t => t.Profile.Id, ct).ConfigureAwait(false);
        var delegated = await db.Set<DelegatedProfileEntity>().AsNoTracking()
            .Where(p => ids.Contains(p.Id) && p.Provisioned).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        foreach (var m in readings.OrderBy(r => r.SampledAt))
        {
            var id = m.ProfileId;
            var target = local.GetValueOrDefault(id);
            var remote = delegated.GetValueOrDefault(id);
            var profile = (IProfileBinding?)target?.Profile ?? remote;
            if (profile is null || profile.BindingId != m.BindingId || profile.Generation != m.Generation
                || profile.DeviceId != m.DeviceId || remote?.PeerId != m.PeerId || remote?.OriginId != m.OriginId)
            {
                continue;
            }

            var ownerId = target?.Device.OwnerId ?? Guid.Empty;
            var label = target?.Device.Name ?? string.Empty;
            if (!accounts.TryGetValue(id, out var account))
            {
                account = TrafficTarget.Describe(profile, ownerId, label);
                accounts.Add(id, account);
                db.Set<ProfileTrafficEntity>().Add(account);
            }

            if (m.SampledAt.ToUnixTimeMilliseconds() <= account.Updated || m.Upload < 0 || m.Download < 0)
            {
                continue;
            }

            var day = TrafficHistory.Day(m.SampledAt);
            var key = (id, day);
            if (!days.TryGetValue(key, out var row))
            {
                row = new ProfileDayEntity { ProfileId = id, Day = day };
                days.Add(key, row);
                db.Set<ProfileDayEntity>().Add(row);
            }
            account.DeviceName = label;
            Observe(account, row, m);
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    internal static void Observe(
        ProfileTrafficEntity account,
        ProfileDayEntity row,
        PersonalMeterReading reading)
    {
        var instant = reading.SampledAt.ToUnixTimeMilliseconds();
        if (instant <= account.Updated || reading.Upload < 0 || reading.Download < 0)
        {
            return;
        }

        var renewed = account.Source != reading.CounterGeneration
            && (account.Source.Length > 0 || account.SeenUpload == 0 && account.SeenDownload == 0);
        var up = renewed || reading.Upload < account.SeenUpload ? reading.Upload : reading.Upload - account.SeenUpload;
        var down = renewed || reading.Download < account.SeenDownload ? reading.Download : reading.Download - account.SeenDownload;
        if (up == 0 && down == 0 && !renewed && instant - account.Updated < 30000 && row.Revision > 0)
        {
            return;
        }
        row.Upload = TrafficAmount.Sum(row.Upload, up);
        row.Download = TrafficAmount.Sum(row.Download, down);
        row.Revision++;
        account.Source = reading.CounterGeneration;
        account.SeenUpload = reading.Upload;
        account.SeenDownload = reading.Download;
        account.Updated = instant;
    }
}
