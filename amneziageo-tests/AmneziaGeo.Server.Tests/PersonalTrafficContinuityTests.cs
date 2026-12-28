using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalTrafficResetDoesNotReinstateARevokedDeviceOrEraseItsHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await TrafficDevicesAsync(bench, ct).ConfigureAwait(false);
        await RecordTrafficAsync(bench, pair, ct).ConfigureAwait(false);
        var db = bench.Db;
        var quota = 10 * GiB;
        var limits = new TrafficLimits(true, QuotaBytes: quota, QuotaAction: TrafficQuotaAction.Block);
        var edit = new TrafficEdit("owner", pair.OwnerId, "0", limits);
        await TrafficPanel.SaveAsync(pair.OwnerId, edit, db, bench.Clock, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(pair.OwnerId, pair.Phone.Id, false, ct).ConfigureAwait(false);
        var reset = new TrafficEdit("owner", pair.OwnerId, "1");
        await TrafficPanel.ResetAsync(pair.OwnerId, reset, db, bench.Clock, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var now = bench.Clock.Now;
        await TrafficCoordinator.PrepareAsync(db, now, ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(db, pair.OwnerId, now, ct).ConfigureAwait(false);
        var owner = new TrafficSubject("owner", pair.OwnerId);
        var window = history.Window(owner, history.Targets);
        Assert.Equal(0, window.Used);
        Assert.Equal(quota, window.Remaining);
        var phone = pair.Phone;
        Assert.DoesNotContain(history.Targets, t => t.Account.DeviceId == phone.Id && t.Current);
        var path = phone.Reader.Root + "/usage?format=mixed";
        var denied = await phone.Reader.SendAsync(ct, path).ConfigureAwait(false);
        Assert.Equal(404, denied.Status);
        var fresh = await pair.Laptop.Reader.IndexAsync(ct).ConfigureAwait(false);
        var laptop = pair.Laptop with { Index = fresh };
        var snapshot = await ReadUsageAsync(bench, laptop, ct).ConfigureAwait(false);
        Assert.Equal(6 * GiB, snapshot.Total.Upload + snapshot.Total.Download);
        Assert.Equal(5 * GiB, snapshot.Current.Upload + snapshot.Current.Download);
        Assert.DoesNotContain(snapshot.Profiles, p => p.Id == phone.Awg || p.Id == phone.Xray);
    }

    [Fact]
    public void PersonalTrafficLateDecemberReportDoesNotReduceJanuaryAllowance()
    {
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 1, TimeSpan.Zero);
        var day = TrafficHistory.Day(now);
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "January" };
        var account = new ProfileTrafficEntity { Id = Guid.NewGuid(), OwnerId = owner.Id };
        var subject = new TrafficSubject("owner", owner.Id);
        var limits = new TrafficLimits(true, QuotaBytes: 120, QuotaAction: TrafficQuotaAction.Block);
        var json = JsonSerializer.Serialize(limits);
        var rule = new PersonalLimitEntity { Settings = json, ResetDay = day - 1, Baseline = 35 };
        var previous = new ProfileDayEntity { ProfileId = account.Id, Day = day - 1 };
        var current = new ProfileDayEntity { ProfileId = account.Id, Day = day };
        var december = new ReportDay(day - 1, 2, 60, 100);
        var january = new ReportDay(day, 1, 3, 5);
        TrafficTransfer.Merge(current, january);
        TrafficTransfer.Merge(previous, december);
        TrafficTransfer.Merge(previous, december);
        var target = new TrafficTarget(account, true, null);
        var rows = new[] { previous, current }.ToLookup(row => row.ProfileId);
        var history = new TrafficHistory(owner, [], [target], rows, new() { [subject] = rule }, now);
        var period = history.Window(subject, history.Targets);
        Assert.Equal(112, period.Remaining);
        var all = history.Amount(account.Id);
        Assert.Equal(168, all.Bytes);
        var grant = new TrafficGrantEntity { ProfileId = account.Id, OwnerId = owner.Id };
        var grants = new Dictionary<Guid, TrafficGrantEntity> { [account.Id] = grant };
        TrafficDistribution.Allocate(history, grants);
        var command = TrafficCommand.Read(grant.Command);
        var rate = command.Effective(day, rows[account.Id]);
        Assert.False(rate.Blocked);
        var slice = Assert.Single(command.Slices);
        Assert.Equal(day, slice.First);
        Assert.Equal(120, slice.Ceiling);
    }
}
