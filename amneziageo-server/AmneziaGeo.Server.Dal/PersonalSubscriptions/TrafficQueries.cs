using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public static class TrafficQueries
{
    public static IQueryable<Guid> AwaitingInitialTrafficLimits(this AppDbContext db)
    {
        var limits = db.Set<PersonalLimitEntity>().FromSqlRaw("""
            SELECT * FROM PersonalTrafficRules
            WHERE json_extract(Settings, '$.Enabled') = 1
              AND (json_extract(Settings, '$.QuotaBytes') > 0
                   OR json_extract(Settings, '$.UploadBitsPerSecond') > 0
                   OR json_extract(Settings, '$.DownloadBitsPerSecond') > 0)
            """);
        var confirmed = db.Set<TrafficGrantEntity>().FromSqlRaw("""
            SELECT * FROM TrafficGrants
            WHERE Acknowledged > 0 AND json_array_length(NULLIF(Confirmed, ''), '$.Slices') > 0
            """);
        return from profile in db.PersonalProfiles
               join device in db.PersonalDevices on profile.DeviceId equals device.Id
               where limits.Any(rule => rule.OwnerId == device.OwnerId
                       && (rule.Scope == "owner" && rule.SubjectId == device.OwnerId
                           || rule.Scope == "device" && rule.SubjectId == device.Id
                           || rule.Scope == "profile" && rule.SubjectId == profile.Id))
                   && !confirmed.Any(grant => grant.OwnerId == device.OwnerId && grant.ProfileId == profile.Id)
               select profile.Id;
    }

    public static IQueryable<Guid> PendingTrafficLimits(this AppDbContext db) =>
        db.Database.SqlQueryRaw<Guid>("""
            SELECT Id AS Value FROM ProfileTraffic
            WHERE Applied = 0 AND json_array_length(NULLIF(Plan, ''), '$.Slices') > 0
            """);
}
