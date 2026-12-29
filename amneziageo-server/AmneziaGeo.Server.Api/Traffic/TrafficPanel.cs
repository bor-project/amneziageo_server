using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Traffic;

internal sealed record TrafficEdit(string Scope, Guid Id, string Stamp, TrafficLimits? Limits = null);

internal sealed record TrafficRow(
    string Scope,
    Guid Id,
    string Name,
    Guid? DeviceId,
    Guid? ServerId,
    string? Protocol,
    string? InterfaceId,
    long UploadBytes,
    long DownloadBytes,
    DateTimeOffset? UpdatedUtc,
    bool Editable,
    TrafficLimits? Limits,
    long UsedBytes,
    long? RemainingBytes,
    string Error,
    string Stamp);

internal static class TrafficPanel
{
    internal static async Task<IResult> ReadAsync(
        Guid ownerId,
        DateOnly? from,
        DateOnly? to,
        HttpContext context,
        AppDbContext db,
        PersonalPanelCatalog catalog,
        TimeProvider time,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        if (from > to)
        {
            throw PanelFault.Invalid();
        }

        return await db.AloneAsync<IResult>(async () =>
        {
            var now = time.GetUtcNow();
            var history = await TrafficHistory.ReadAsync(db, ownerId, now, ct).ConfigureAwait(false);
            var all = await catalog.ReadAsync(ct).ConfigureAwait(false);
            var rows = Rows(history, all, from, to);
            var legacyXray = await db.Set<PersonalAdoptionEntity>().AsNoTracking()
                .Where(r => r.OwnerId == ownerId && (r.LegacyUpload > 0 || r.LegacyDownload > 0))
                .OrderBy(r => r.Confirmation)
                .Select(r => new { Name = r.LegacyName, UploadBytes = r.LegacyUpload, DownloadBytes = r.LegacyDownload })
                .ToArrayAsync(ct).ConfigureAwait(false);
            var answer = new { rows, legacyXray };
            return Results.Ok(answer);
        }, ct).ConfigureAwait(false);
    }

    internal static TrafficRow[] Rows(
        TrafficHistory history,
        PanelCatalog catalog,
        DateOnly? from,
        DateOnly? to)
    {
        var names = catalog.Interfaces.ToDictionary(x => (x.ServerId, x.Protocol, x.InterfaceId), x => $"{x.Server} · {x.Name}");
        var result = new List<TrafficRow>();
        var owner = new TrafficSubject("owner", history.Owner.Id);
        Add(owner, history.Owner.Name, history.Targets);
        var groups = history.Targets.ToLookup(x => x.Account.DeviceId);
        var deviceIds = history.Devices.Keys.Union(groups.Select(g => g.Key)).Order();
        foreach (var id in deviceIds)
        {
            var members = groups[id].OrderBy(x => x.Account.Id).ToArray();
            var name = history.Devices.GetValueOrDefault(id)?.Name ?? members[0].Account.DeviceName;
            var subject = new TrafficSubject("device", id);
            Add(subject, name, members);
            foreach (var target in members)
            {
                var account = target.Account;
                var profile = new TrafficSubject("profile", account.Id);
                var key = (account.ServerId, account.Protocol, account.InterfaceId);
                var title = target.Profile?.Name ?? names.GetValueOrDefault(key, account.Name);
                TrafficTarget[] one = [target];
                Add(profile, title, one, account);
            }
        }
        return result.ToArray();

        void Add(
            TrafficSubject subject,
            string name,
            TrafficTarget[] members,
            ProfileTrafficEntity? account = null)
        {
            var total = default(TrafficAmount);
            var first = from?.DayNumber ?? 0;
            var last = to?.DayNumber ?? int.MaxValue;
            var error = string.Empty;
            var oldest = default(DateTimeOffset?);
            var threshold = history.Now.AddMinutes(-2).ToUnixTimeMilliseconds();
            foreach (var target in members)
            {
                total += history.Amount(target.Account.Id, first, last);
                if (!target.Current)
                {
                    continue;
                }

                var at = target.Account.Updated;
                if (target.Account.Error == "apply")
                {
                    error = "apply";
                }
                else if (error.Length == 0 && (at < threshold || target.Account.Error.Length > 0))
                {
                    error = "unavailable";
                }
                if (at > 0)
                {
                    var updated = DateTimeOffset.FromUnixTimeMilliseconds(at);
                    if (oldest is null || oldest > updated)
                    {
                        oldest = updated;
                    }
                }
            }

            var window = history.Window(subject, members);
            var stamp = window.Stamp.ToString(CultureInfo.InvariantCulture);
            var editable = history.Editable(subject);
            var row = new TrafficRow(
                subject.Scope, subject.Id, name, account?.DeviceId, account?.ServerId, account?.Protocol, account?.InterfaceId,
                total.Upload, total.Download, oldest, editable, window.Limits, window.Used, window.Remaining, error, stamp);
            result.Add(row);
        }
    }

    internal static Task<IResult> SaveAsync(
        Guid ownerId,
        TrafficEdit edit,
        AppDbContext db,
        TimeProvider time,
        CancellationToken ct) => WriteAsync(ownerId, edit, db, time, false, ct);

    internal static Task<IResult> ResetAsync(
        Guid ownerId,
        TrafficEdit edit,
        AppDbContext db,
        TimeProvider time,
        CancellationToken ct) => WriteAsync(ownerId, edit, db, time, true, ct);

    private static Task<IResult> WriteAsync(
        Guid ownerId,
        TrafficEdit edit,
        AppDbContext db,
        TimeProvider time,
        bool reset,
        CancellationToken ct)
    {
        if (!reset && (edit.Limits is null || TrafficLimitsRules.Check(edit.Limits) is not null))
        {
            throw PanelFault.Invalid();
        }

        return db.AloneAsync<IResult>(async () =>
        {
            var now = time.GetUtcNow();
            var history = await TrafficHistory.ReadAsync(db, ownerId, now, ct).ConfigureAwait(false);
            var subject = new TrafficSubject(edit.Scope, edit.Id);
            if (!history.Editable(subject))
            {
                throw PanelFault.Missing();
            }
            var members = history.Members(subject);
            var old = history.Window(subject, members);
            if (old.Stamp.ToString(CultureInfo.InvariantCulture) != edit.Stamp)
            {
                throw PanelFault.Stale();
            }

            var limits = db.Set<PersonalLimitEntity>();
            if (!history.Rules.TryGetValue(subject, out var rule))
            {
                rule = new PersonalLimitEntity { OwnerId = ownerId, Scope = edit.Scope, SubjectId = edit.Id };
                limits.Add(rule);
            }
            else
            {
                limits.Attach(rule);
            }

            if (reset)
            {
                if (!old.Remaining.HasValue)
                {
                    throw PanelFault.Invalid();
                }
                var today = TrafficHistory.Day(now);
                rule.ResetDay = today;
                rule.Baseline = 0;
                foreach (var member in members)
                {
                    var amount = history.Amount(member.Account.Id, today, today);
                    rule.Baseline = TrafficAmount.Sum(rule.Baseline, amount.Bytes);
                }
            }
            else
            {
                rule.Settings = JsonSerializer.Serialize(edit.Limits);
            }
            rule.Stamp++;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return Results.NoContent();
        }, ct);
    }
}
