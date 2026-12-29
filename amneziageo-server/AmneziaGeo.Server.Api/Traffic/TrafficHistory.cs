using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Traffic;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace AmneziaGeo.Server.Api.Traffic;

internal readonly record struct TrafficAmount(long Upload, long Download)
{
    internal long Bytes => Sum(Upload, Download);

    internal static long Sum(long a, long b) => long.MaxValue - a < b ? long.MaxValue : a + b;

    public static TrafficAmount operator +(TrafficAmount a, TrafficAmount b)
    {
        var up = Sum(a.Upload, b.Upload);
        var down = Sum(a.Download, b.Download);
        return new TrafficAmount(up, down);
    }
}

internal readonly record struct TrafficSubject(string Scope, Guid Id);

internal sealed record TrafficTarget(
    ProfileTrafficEntity Account,
    bool Current,
    PersonalProfileEntity? Profile)
{
    internal IEnumerable<TrafficSubject> Subjects()
    {
        yield return new TrafficSubject("owner", Account.OwnerId);
        yield return new TrafficSubject("device", Account.DeviceId);
        yield return new TrafficSubject("profile", Account.Id);
    }

    internal static ProfileTrafficEntity Describe(
        IProfileBinding profile,
        Guid ownerId,
        string deviceName)
    {
        var code = PanelTarget.Code(profile.Protocol);
        return new ProfileTrafficEntity
        {
            Id = profile.Id, DeviceId = profile.DeviceId, OwnerId = ownerId,
            ServerId = profile.ServerId, Protocol = code,
            InterfaceId = profile.InterfaceId, DeviceName = deviceName,
            Name = $"{code} · {profile.InterfaceId}"
        };
    }
}

internal sealed record TrafficHistory(
    PersonalOwnerEntity Owner,
    Dictionary<Guid, PersonalDeviceEntity> Devices,
    TrafficTarget[] Targets,
    ILookup<Guid, ProfileDayEntity> Days,
    Dictionary<TrafficSubject, PersonalLimitEntity> Rules,
    DateTimeOffset Now)
{
    internal static int Day(DateTimeOffset utc)
    {
        var date = DateOnly.FromDateTime(utc.UtcDateTime);
        return date.DayNumber;
    }

    internal static async Task<TrafficHistory> ReadAsync(
        AppDbContext db,
        Guid ownerId,
        DateTimeOffset now,
        CancellationToken ct,
        int minimumDay = 0)
    {
        var owner = await db.PersonalOwners.AsNoTracking().SingleOrDefaultAsync(o => o.Id == ownerId, ct)
            .ConfigureAwait(false) ?? throw PanelFault.Missing();
        var devices = await db.PersonalDevices.AsNoTracking().Where(d => d.OwnerId == ownerId)
            .ToDictionaryAsync(d => d.Id, ct).ConfigureAwait(false);
        var accounts = db.Set<ProfileTrafficEntity>().AsNoTracking().Where(row => row.OwnerId == ownerId);
        var saved = await accounts.ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var profiles = await (from p in db.PersonalProfiles.AsNoTracking()
                              join d in db.PersonalDevices on p.DeviceId equals d.Id
                              where d.OwnerId == ownerId
                              select p).ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        foreach (var profile in profiles.Values)
        {
            var name = devices[profile.DeviceId].Name;
            if (!saved.ContainsKey(profile.Id))
            {
                saved[profile.Id] = TrafficTarget.Describe(profile, ownerId, name);
            }
            saved[profile.Id].DeviceName = name;
            saved[profile.Id].Name = profile.Name ?? saved[profile.Id].Name;
        }

        var targets = new List<TrafficTarget>();
        foreach (var account in saved.Values)
        {
            profiles.TryGetValue(account.Id, out var profile);
            var active = profile is { Allowed: true, Provisioned: true, Retiring: false };
            targets.Add(new TrafficTarget(account, active, profile));
        }

        var days = await (from day in db.Set<ProfileDayEntity>().AsNoTracking()
                          join account in accounts on day.ProfileId equals account.Id
                          where day.Day >= minimumDay
                          select day).ToArrayAsync(ct).ConfigureAwait(false);
        var rules = await db.Set<PersonalLimitEntity>().AsNoTracking().Where(l => l.OwnerId == ownerId)
            .ToDictionaryAsync(l => new TrafficSubject(l.Scope, l.SubjectId), ct).ConfigureAwait(false);
        var index = days.ToLookup(row => row.ProfileId);
        var all = targets.ToArray();
        return new TrafficHistory(owner, devices, all, index, rules, now);
    }

    internal TrafficAmount Amount(Guid profile, int from = 0, int to = int.MaxValue)
    {
        var amount = default(TrafficAmount);
        foreach (var day in Days[profile])
        {
            if (day.Day >= from && day.Day <= to)
            {
                amount += new TrafficAmount(day.Upload, day.Download);
            }
        }
        return amount;
    }

    internal TrafficTarget[] Members(TrafficSubject subject) => subject.Scope switch
    {
        "owner" when Owner.Id == subject.Id => Targets,
        "device" => Targets.Where(t => t.Account.DeviceId == subject.Id).ToArray(),
        "profile" => Targets.Where(t => t.Account.Id == subject.Id).ToArray(),
        _ => []
    };

    internal bool Editable(TrafficSubject subject) => subject.Scope switch
    {
        "owner" => subject.Id == Owner.Id,
        "device" => Devices.ContainsKey(subject.Id),
        "profile" => Targets.Any(t => t.Account.Id == subject.Id && t.Profile is not null),
        _ => false
    };

    internal LimitWindow Window(TrafficSubject subject, IReadOnlyList<TrafficTarget> targets)
    {
        var row = Rules.GetValueOrDefault(subject);
        var limits = row is null ? null : JsonSerializer.Deserialize<TrafficLimits>(row.Settings);
        var period = limits?.Period ?? TrafficLimitPeriod.Month;
        var (start, end) = TrafficPeriods.At(period, Now);
        var first = Day(start);
        var last = Day(end) - 1;
        var reset = row is not null && row.ResetDay >= first && row.ResetDay <= last;
        var from = reset ? row!.ResetDay : first;
        var used = default(TrafficAmount);
        foreach (var target in targets)
        {
            used += Amount(target.Account.Id, from, last);
        }
        var baseline = reset ? row!.Baseline : 0;
        var usage = Math.Max(0, used.Bytes - baseline);
        return new LimitWindow(limits, from, last, usage, row?.Stamp ?? 0);
    }
}

internal sealed record LimitWindow(
    TrafficLimits? Limits,
    int First,
    int Last,
    long Used,
    long Stamp)
{
    internal long? Remaining => Limits is { Enabled: true, QuotaBytes: > 0 }
        ? Math.Max(0, Limits.QuotaBytes - Used)
        : null;
}
