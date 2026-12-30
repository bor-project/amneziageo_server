using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayAdmissionDevices
{
    internal enum Slot { Available, Bound, Full }

    internal static async Task<bool> ClaimAsync(
        AppDbContext db,
        IDataProtectionProvider protection,
        ProfileAdmissionEntity rule,
        string device,
        CancellationToken ct)
    {
        var query =
            from config in db.XrayConfigurations.AsNoTracking()
            join policy in db.XrayClientPolicies on config.ClientId equals policy.ClientId
            where config.Id == rule.XrayId
            select new { config.Client, policy.LimitHwid };
        var target = await query.SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (target is null)
        {
            return false;
        }
        var records = new XraySettingsRecords(protection);
        var credential = records.Credential(target.Client);
        var fingerprint = NativeXrayAccess.Fingerprint(credential, device);
        if (target.LimitHwid is > 0
            && await InspectAsync(db, target.Client.Id, fingerprint, target.LimitHwid.Value, ct).ConfigureAwait(false) == Slot.Full)
        {
            return false;
        }
        rule.XrayDeviceHash = fingerprint;
        return true;
    }

    internal static async Task<Slot> InspectAsync(
        AppDbContext db,
        Guid account,
        string fingerprint,
        int limit,
        CancellationToken ct)
    {
        var known = db.XrayDevices.Where(row => row.ClientId == account)
            .Select(row => new { Hash = row.DeviceHash, Bound = false });
        var attached =
            from row in db.ProfileAdmissions
            join binding in db.XrayConfigurations on row.XrayId equals binding.Id
            where binding.ClientId == account && row.XrayDeviceHash != null
            select new { Hash = row.XrayDeviceHash!, Bound = true };
        var slots = await known.Concat(attached).ToListAsync(ct).ConfigureAwait(false);
        if (slots.Any(item => item.Bound && item.Hash == fingerprint))
        {
            return Slot.Bound;
        }
        var hashes = slots.Select(item => item.Hash).ToHashSet(StringComparer.Ordinal);
        return hashes.Count < limit || hashes.Contains(fingerprint) ? Slot.Available : Slot.Full;
    }
}
