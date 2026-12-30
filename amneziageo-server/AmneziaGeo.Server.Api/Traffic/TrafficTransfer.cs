using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Traffic;

internal sealed record ReportDay(int Day, long Revision, long Upload, long Download);
internal sealed record TrafficPull(int From, TrafficCommand Command);
internal sealed record TrafficReport(
    long Applied,
    long Updated,
    string Error,
    ReportDay[] Days,
    bool More);

internal static class TrafficTransfer
{
    private const int Page = 32;

    internal static async Task SuspendAsync(
        AppDbContext db,
        Guid profileId,
        CancellationToken ct)
    {
        var account = await db.Set<ProfileTrafficEntity>().SingleOrDefaultAsync(a => a.Id == profileId, ct)
            .ConfigureAwait(false);
        if (account is not null)
        {
            TrafficCommand.Suspend(account);
        }
    }

    internal static async Task<DelegationReply?> ProvideAsync(
        AppDbContext db,
        DelegatedProfileEntity binding,
        TrafficPull pull,
        CancellationToken ct)
    {
        if (pull.From < 0 || pull.Command is not { Suspended: false } || !pull.Command.Valid())
        {
            return null;
        }
        var id = binding.Id;
        return await db.AloneAsync<DelegationReply?>(async () =>
        {
            var authorized = await db.Set<DelegatedProfileEntity>().AsNoTracking()
                .AnyAsync(p => p.Id == id && p.Allowed && p.Provisioned && !p.Retiring
                    && p.Generation == binding.Generation && p.LinkId == binding.LinkId && p.GrantId == binding.GrantId
                    && db.Set<InterfaceGrantEntity>().Any(g => g.Id == p.GrantId && g.LinkId == p.LinkId
                        && g.PeerId == p.PeerId && g.InterfaceId == p.InterfaceId && g.Protocol == p.Protocol), ct)
                .ConfigureAwait(false);
            if (!authorized)
            {
                return null;
            }
            var account = await db.Set<ProfileTrafficEntity>().SingleOrDefaultAsync(a => a.Id == id, ct)
                .ConfigureAwait(false);
            if (account is null)
            {
                account = TrafficTarget.Describe(binding, Guid.Empty, string.Empty);
                db.Set<ProfileTrafficEntity>().Add(account);
            }

            var current = TrafficCommand.Read(account.Plan);
            var encoded = pull.Command.Encode();
            var original = current with { Suspended = false };
            if (pull.Command.Sequence < current.Sequence
                || pull.Command.Sequence == current.Sequence && encoded != original.Encode())
            {
                return null;
            }
            if (pull.Command.Sequence > current.Sequence || current.Suspended)
            {
                account.Plan = encoded;
            }

            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            var days = await db.Set<ProfileDayEntity>().AsNoTracking()
                .Where(d => d.ProfileId == id && d.Day >= pull.From)
                .OrderBy(d => d.Day).Take(Page + 1)
                .Select(d => new ReportDay(d.Day, d.Revision, d.Upload, d.Download)).ToArrayAsync(ct)
                .ConfigureAwait(false);
            var more = days.Length > Page;
            var page = more ? days[..Page] : days;
            var report = new TrafficReport(account.Applied, account.Updated, account.Error, page, more);
            return new DelegationReply("ok") { Traffic = report };
        }, ct).ConfigureAwait(false);
    }

    internal static async Task ImportAsync(
        AppDbContext db,
        Guid ownerId,
        PersonalProfileEntity expected,
        TrafficReport report,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var next = now.AddMinutes(5);
        var latest = TrafficHistory.Day(next);
        if (report.Days is not { Length: <= Page } || report.Days.Any(d => d is null
                || d.Day < 1 || d.Day > latest || d.Upload < 0 || d.Download < 0 || d.Revision < 1)
            || report.Updated < 0 || report.Updated > next.ToUnixTimeMilliseconds()
            || report.Applied < 0 || report.Error is not ("" or "apply" or "unavailable"))
        {
            return;
        }

        await db.AloneAsync(async () =>
        {
            var target = await (from p in db.PersonalProfiles.AsNoTracking()
                                join d in db.PersonalDevices on p.DeviceId equals d.Id
                                where d.OwnerId == ownerId && p.Id == expected.Id && p.Allowed && p.Provisioned
                                    && !p.Retiring && p.ServerId == expected.ServerId
                                    && p.RemoteGrantId == expected.RemoteGrantId && p.RemoteGrantId != null
                                    && p.Generation == expected.Generation
                                select new { Profile = p, DeviceName = d.Name })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (target is null)
            {
                return;
            }

            var id = target.Profile.Id;
            var grant = await db.Set<TrafficGrantEntity>()
                .SingleOrDefaultAsync(g => g.OwnerId == ownerId && g.ProfileId == id, ct).ConfigureAwait(false);
            if (grant is null || report.Applied > grant.Sequence)
            {
                return;
            }
            var account = await db.Set<ProfileTrafficEntity>().SingleOrDefaultAsync(a => a.Id == id, ct)
                .ConfigureAwait(false);
            if (account is null)
            {
                account = TrafficTarget.Describe(target.Profile, ownerId, target.DeviceName);
                db.Set<ProfileTrafficEntity>().Add(account);
            }
            account.DeviceName = target.DeviceName;
            var dates = report.Days.Select(r => r.Day).ToArray();
            var existing = await db.Set<ProfileDayEntity>().Where(d => d.ProfileId == id && dates.Contains(d.Day))
                .ToDictionaryAsync(d => d.Day, ct).ConfigureAwait(false);
            foreach (var sample in report.Days)
            {
                if (!existing.TryGetValue(sample.Day, out var day))
                {
                    day = new ProfileDayEntity { ProfileId = id, Day = sample.Day };
                    db.Set<ProfileDayEntity>().Add(day);
                    existing.Add(sample.Day, day);
                }
                Merge(day, sample);
                grant.Report = Math.Max(grant.Report, sample.Day);
            }

            if (!report.More && report.Updated >= account.Updated)
            {
                account.Updated = report.Updated;
                account.Error = report.Error;
                account.Applied = Math.Max(account.Applied, report.Applied);
                if (report.Applied == grant.Sequence && report.Error.Length == 0)
                {
                    grant.Confirmed = grant.Command;
                    grant.Acknowledged = grant.Sequence;
                }
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    internal static void Merge(ProfileDayEntity row, ReportDay sample)
    {
        if (sample.Day == row.Day && sample.Revision > row.Revision
            && sample.Upload >= row.Upload && sample.Download >= row.Download)
        {
            row.Upload = sample.Upload;
            row.Download = sample.Download;
            row.Revision = sample.Revision;
        }
    }
}
