using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalTrafficDistributionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReturnMustBeConfirmedBeforeAnotherNodeCanSpendTheSameBytes()
    {
        long[] balances = [0, 3];
        var requested = TrafficDistribution.Divide(3, balances, true);
        Assert.Equal([0L, 1L], requested);
        var retry = TrafficDistribution.Divide(3, balances, true);
        Assert.Equal(requested, retry);
        var afterAck = TrafficDistribution.Divide(3, requested, true);
        Assert.Equal([2L, 1L], afterAck);
        var spent = 6L + 1L;
        var total = spent + afterAck.Sum();
        Assert.Equal(10, total);
    }

    [Fact]
    public void TwoNodesRecycleTwoGiBOnlyOnceAfterTheAcknowledgement()
    {
        const long unit = 1L << 30;
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "Quota" };
        var first = TrafficHistory.Day(Now);
        var a = Entry(owner.Id, first, 6);
        var b = Entry(owner.Id, first, 4);
        var members = new[] { a.Target, b.Target };
        var grants = new Dictionary<Guid, TrafficGrantEntity>
        {
            [a.Target.Account.Id] = a.Grant,
            [b.Target.Account.Id] = b.Grant
        };
        var readings = new[]
        {
            new ProfileDayEntity { ProfileId = a.Target.Account.Id, Day = first, Upload = 6 * unit },
            new ProfileDayEntity { ProfileId = b.Target.Account.Id, Day = first, Download = unit }
        };
        var days = readings.ToLookup(d => d.ProfileId);
        var key = new TrafficSubject("owner", owner.Id);
        var limits = new TrafficLimits(true, 100000000, 0, 10 * unit, "day", QuotaAction: "block");
        var settings = JsonSerializer.Serialize(limits);
        var rule = new PersonalLimitEntity { Settings = settings };
        var history = new TrafficHistory(owner, [], members, days, new() { [key] = rule }, Now);
        var window = history.Window(key, members);
        Assert.Equal(7 * unit, window.Used);
        Assert.Equal(3 * unit, window.Remaining);

        TrafficDistribution.Allocate(history, grants);
        var command = b.Grant.Command;
        Assert.Equal(2 * unit, Slice(b.Grant).Ceiling);
        Assert.Equal(6 * unit, Slice(a.Grant).Ceiling);
        TrafficDistribution.Allocate(history, grants);
        Assert.Equal(command, b.Grant.Command);
        Assert.Equal(6 * unit, Slice(a.Grant).Ceiling);
        b.Grant.Confirmed = command;
        b.Grant.Acknowledged = b.Grant.Sequence;
        TrafficDistribution.Allocate(history, grants);
        Assert.Equal(8 * unit, Slice(a.Grant).Ceiling);
        Assert.Equal(2 * unit, Slice(b.Grant).Ceiling);
        var before = a.Grant.Command;
        TrafficDistribution.Allocate(history, grants);
        Assert.Equal(before, a.Grant.Command);
        a.Grant.Confirmed = before;
        a.Grant.Acknowledged = a.Grant.Sequence;

        var retiring = new PersonalProfileEntity
        {
            InterfaceId = "1",
            BindingId = b.Target.Account.Id.ToString("D"),
            RemoteGrantId = Guid.NewGuid(),
            PendingAction = AssignmentAction.Revoke,
            Retiring = true,
            Provisioned = true
        };
        members[1] = b.Target with { Current = false, Profile = retiring };
        TrafficDistribution.Allocate(history, grants);
        var active = Slice(a.Grant);
        Assert.Equal(8 * unit, active.Ceiling);
        Assert.Equal(50000000, active.Normal.Upload);
        retiring.Allowed = true;
        retiring.PendingAction = AssignmentAction.Create;
        retiring.Provisioned = false;
        TrafficDistribution.Allocate(history, grants);
        var held = Slice(a.Grant);
        Assert.Equal(8 * unit, held.Ceiling);
        Assert.Equal(50000000, held.Normal.Upload);
        Assert.Equal(before, a.Grant.Command);

        retiring.Retiring = false;
        retiring.RemoteGrantId = null;
        retiring.BindingId = null;
        TrafficDistribution.Allocate(history, grants);
        var finished = Slice(a.Grant);
        Assert.Equal(9 * unit, finished.Ceiling);
        Assert.Equal(100000000, finished.Normal.Upload);
    }

    [Fact]
    public void FullReturnAfterSixAndTwoGiBRequiresConfirmedRemoval()
    {
        const long unit = 1L << 30;
        const long budget = 10 * unit;
        const long spent = 8 * unit;
        const long free = 2 * unit;
        const long initial = 6 * unit;
        const long final = initial + free;
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "Quota" };
        var first = TrafficHistory.Day(Now);
        var a = Entry(owner.Id, first, 6);
        var b = Entry(owner.Id, first, 4);
        var remote = new PersonalProfileEntity
        {
            InterfaceId = "1",
            BindingId = b.Target.Account.Id.ToString("D"),
            RemoteGrantId = Guid.NewGuid(),
            PendingAction = AssignmentAction.Revoke,
            Retiring = true,
            Provisioned = true
        };
        var retiring = b.Target with { Current = false, Profile = remote };
        var members = new[] { a.Target, retiring };
        var grants = new Dictionary<Guid, TrafficGrantEntity>
        {
            [a.Target.Account.Id] = a.Grant,
            [b.Target.Account.Id] = b.Grant
        };
        var readings = new[]
        {
            new ProfileDayEntity { ProfileId = a.Target.Account.Id, Day = first, Upload = initial },
            new ProfileDayEntity { ProfileId = b.Target.Account.Id, Day = first, Download = 2 * unit }
        };
        var days = readings.ToLookup(d => d.ProfileId);
        var key = new TrafficSubject("owner", owner.Id);
        var limits = new TrafficLimits(true, 100_000_000, 0, budget, "day", QuotaAction: "block");
        var settings = JsonSerializer.Serialize(limits);
        var rule = new PersonalLimitEntity { Settings = settings };
        var rules = new Dictionary<TrafficSubject, PersonalLimitEntity> { [key] = rule };
        var history = new TrafficHistory(owner, [], members, days, rules, Now);
        var window = history.Window(key, members);
        Assert.Equal(spent, window.Used);
        Assert.Equal(free, window.Remaining);
        TrafficDistribution.Allocate(history, grants);
        var waiting = Slice(a.Grant);
        Assert.Equal(initial, waiting.Ceiling);
        TrafficDistribution.Allocate(history, grants);
        var retry = Slice(a.Grant);
        Assert.Equal(initial, retry.Ceiling);

        remote.Retiring = false;
        remote.RemoteGrantId = null;
        remote.BindingId = null;
        remote.Provisioned = false;
        TrafficDistribution.Allocate(history, grants);
        var released = Slice(a.Grant);
        Assert.Equal(final, released.Ceiling);
        var command = a.Grant.Command;
        a.Grant.Confirmed = command;
        a.Grant.Acknowledged = a.Grant.Sequence;
        TrafficDistribution.Allocate(history, grants);
        Assert.Equal(command, a.Grant.Command);
    }

    private static (TrafficTarget Target, TrafficGrantEntity Grant) Entry(
        Guid ownerId,
        int first,
        int gib)
    {
        const long unit = 1L << 30;
        var id = Guid.NewGuid();
        var account = new ProfileTrafficEntity { Id = id, OwnerId = ownerId, ServerId = Guid.NewGuid() };
        var target = new TrafficTarget(account, true, null);
        var rate = new ProfileRate(false, 50000000, 0);
        var blocked = new ProfileRate(true, 0, 0);
        var slice = new TrafficSlice("owner", first, first, gib * unit, rate, blocked);
        var plan = new TrafficCommand(1, [slice]);
        var saved = plan.Encode();
        var grant = new TrafficGrantEntity
        {
            ProfileId = id, OwnerId = ownerId, Sequence = 1, Acknowledged = 1, Command = saved, Confirmed = saved
        };
        return (target, grant);
    }

    private static TrafficSlice Slice(TrafficGrantEntity grant)
    {
        var command = TrafficCommand.Read(grant.Command);
        return Assert.Single(command.Slices);
    }

    [Fact]
    public void ConcurrentGrantsCannotExceedUnreservedVolume()
    {
        var random = new Random(2319);
        for (var n = 0; n < 1000; n++)
        {
            var held = new long[random.Next(1, 25)];
            for (var i = 0; i < held.Length; i++)
            {
                held[i] = random.NextInt64(0, 1_000_000_000_000);
            }
            var budget = random.NextInt64(0, 20_000_000_000_000);
            var prior = held.Sum();
            var updated = TrafficDistribution.Divide(budget, held, true);
            var worst = held.Zip(updated, Math.Max).Sum();
            var maximum = Math.Max(prior, budget);
            Assert.InRange(worst, 0, maximum);
        }
    }

    [Fact]
    public void CountersSurviveGenerationChangesAndReplayedReadings()
    {
        var account = new ProfileTrafficEntity();
        var row = new ProfileDayEntity();
        var first = new PersonalMeterReading(Guid.Empty, Guid.Empty, null, null, 1, "1", 19, 13, Now);
        TrafficCollection.Observe(account, row, first);
        TrafficCollection.Observe(account, row, first);
        var later = first with { SampledAt = Now.AddSeconds(1), Generation = 2, Upload = 26 };
        TrafficCollection.Observe(account, row, later);
        TrafficCollection.Observe(account, row, first);
        Assert.Equal(26, row.Upload);
        Assert.Equal(13, row.Download);
        var restarted = later with { SampledAt = Now.AddSeconds(2), CounterGeneration = "new", Upload = 2, Download = 50 };
        TrafficCollection.Observe(account, row, restarted);
        Assert.Equal(28, row.Upload);
        Assert.Equal(63, row.Download);
        var reset = restarted with { SampledAt = Now.AddSeconds(3), Upload = 1, Download = 0 };
        TrafficCollection.Observe(account, row, reset);
        Assert.Equal(29, row.Upload);
        Assert.Equal(63, row.Download);
    }

    [Fact]
    public void ReportsAreCumulativePerDayAndNeverMoveCountersBackwards()
    {
        var row = new ProfileDayEntity { Day = 123 };
        var first = new ReportDay(123, 1, 3, 5);
        var next = first with { Revision = 2, Download = 12 };
        var stale = next with { Revision = 3, Download = 10 };
        var wrong = next with { Day = 124, Revision = 4, Download = 100 };
        TrafficTransfer.Merge(row, next);
        TrafficTransfer.Merge(row, first);
        TrafficTransfer.Merge(row, next);
        TrafficTransfer.Merge(row, stale);
        TrafficTransfer.Merge(row, wrong);
        Assert.Equal(3, row.Upload);
        Assert.Equal(12, row.Download);
        Assert.Equal(2, row.Revision);
    }

    [Fact]
    public void ThreeScopesEnforceIndependentDirectionsAndPreserveAdministrativeBlocks()
    {
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "Office" };
        var laptop = Guid.NewGuid();
        var phone = Guid.NewGuid();
        var targets = new[] { Target(laptop), Target(laptop), Target(phone) };
        var days = new List<ProfileDayEntity>();
        var grants = targets.ToDictionary(x => x.Account.Id, _ => new TrafficGrantEntity());
        var rules = new Dictionary<TrafficSubject, PersonalLimitEntity>();
        var history = MakeHistory();
        TrafficDistribution.Allocate(history, grants);
        Assert.All(grants.Values, g => Assert.Equal(0, g.Sequence));
        Policy("owner", owner.Id, 100000000, 90000000, 10);
        Policy("device", laptop, 60000000, 30000000, 8);
        Policy("profile", targets[1].Account.Id, 20000000, 12000000, 2);
        TrafficDistribution.Allocate(history, grants);
        var before = grants.Values.Select(g => g.Command).ToArray();
        TrafficDistribution.Allocate(history, grants);
        var after = grants.Values.Select(g => g.Command).ToArray();
        Assert.Equal(before, after);
        var today = TrafficHistory.Day(Now);
        var speeds = targets.Select(t => Read(t).Effective(today, days)).ToArray();
        var sumUp = speeds.Sum(s => s.Upload);
        var sumDown = speeds.Sum(s => s.Download);
        var laptopUp = speeds[0].Upload + speeds[1].Upload;
        var laptopDown = speeds[0].Download + speeds[1].Download;
        Assert.Equal(100000000, sumUp);
        Assert.Equal(90000000, sumDown);
        Assert.Equal(60000000, laptopUp);
        Assert.Equal(30000000, laptopDown);
        Assert.Equal(20000000, speeds[1].Upload);
        Assert.Equal(12000000, speeds[1].Download);
        var profile = Read(targets[1]);
        var usage = new ProfileDayEntity { ProfileId = targets[1].Account.Id, Day = today, Download = 2 };
        days.Add(usage);
        var blocked = profile.Effective(today, days);
        Assert.True(blocked.Blocked);
        var other = Read(targets[0]);
        var separate = other.Effective(today, []);
        Assert.False(separate.Blocked);
        var phonePlan = Read(targets[2]);
        var isolated = phonePlan.Effective(today, []);
        Assert.False(isolated.Blocked);
        var expired = phonePlan.Effective(today + 32, []);
        Assert.True(expired.Blocked);

        TrafficTarget Target(Guid device)
        {
            var row = new ProfileTrafficEntity { Id = Guid.NewGuid(), OwnerId = owner.Id, DeviceId = device };
            return new TrafficTarget(row, true, null);
        }

        TrafficHistory MakeHistory()
        {
            var index = days.ToLookup(d => d.ProfileId);
            return new TrafficHistory(owner, [], targets, index, rules, Now);
        }

        TrafficCommand Read(TrafficTarget target)
        {
            var grant = grants[target.Account.Id];
            return TrafficCommand.Read(grant.Command);
        }

        void Policy(string scope, Guid id, long up, long down, long bytes)
        {
            var limit = new TrafficLimits(true, up, down, bytes, QuotaAction: TrafficQuotaAction.Block);
            var subject = new TrafficSubject(scope, id);
            var settings = JsonSerializer.Serialize(limit);
            rules[subject] = new PersonalLimitEntity { Settings = settings, Stamp = 1 };
        }
    }

    [Fact]
    public void ThrottleDoesNotIncreaseTheRateAndOldPeriodTrafficIsExcluded()
    {
        var normal = new ProfileRate(false, 40, 100);
        var reduced = new ProfileRate(false, 80, 16);
        var effective = normal.Combine(reduced);
        var limit = new TrafficSlice("profile", 10, 20, 15, normal, effective);
        var command = new TrafficCommand(1, [limit]);
        var previous = new ProfileDayEntity { Day = 9, Download = 100 };
        var active = new ProfileDayEntity { Day = 11, Upload = 13, Download = 1 };
        var current = command.Effective(11, [previous, active]);
        Assert.Equal(normal, current);
        active.Download++;
        var spent = command.Effective(11, [previous, active]);
        Assert.False(spent.Blocked);
        Assert.Equal(40, spent.Upload);
        Assert.Equal(16, spent.Download);
    }
}
