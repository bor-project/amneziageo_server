using System.Text.Json;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalTrafficRedistributionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReturningProfilesWaitForOutstandingIncreasesAndConfirmedReductions(bool deliverBeforeReturn)
    {
        const long quota = 8L << 30;
        var now = DateTimeOffset.UtcNow;
        var day = TrafficHistory.Day(now);
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "Office" };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var targets = new[]
        {
            Local(first), Local(first), Remote(first), Remote(first),
            Local(second), Local(second), Remote(second), Remote(second)
        };
        var noReadings = Array.Empty<ProfileDayEntity>();
        var index = noReadings.ToLookup(row => row.ProfileId);
        var rules = new Dictionary<TrafficSubject, PersonalLimitEntity>();
        var devices = new Dictionary<Guid, PersonalDeviceEntity>();
        var history = new TrafficHistory(owner, devices, targets, index, rules, now);
        var grants = targets.ToDictionary(t => t.Account.Id, t => new TrafficGrantEntity
        {
            OwnerId = owner.Id,
            ProfileId = t.Account.Id
        });
        var applied = new Dictionary<Guid, TrafficCommand>();
        var laptopProfiles = targets[..4].Select(target => target.Account.Id).ToHashSet();
        SetLimit("owner", owner.Id, 100_000_000, 80_000_000, quota);
        SetLimit("device", first, 60_000_000, 40_000_000);
        SetLimit("profile", targets[0].Account.Id, 20_000_000, 8_000_000);

        TrafficDistribution.Allocate(history, grants);
        foreach (var target in targets)
        {
            ApplyCurrent(target);
        }
        CheckFull();

        var returning = targets[4..];
        targets[4] = returning[0] with { Current = false };
        targets[5] = returning[1] with { Current = false };
        applied.Remove(targets[4].Account.Id);
        applied.Remove(targets[5].Account.Id);
        for (var i = 6; i < 8; i++)
        {
            var profile = targets[i].Profile!;
            profile.Retiring = true;
            profile.Provisioned = false;
            targets[i] = targets[i] with { Current = false };
        }
        TrafficDistribution.Allocate(history, grants);
        var delayed = targets[2..4].ToDictionary(t => t.Account.Id, Plan);
        foreach (var target in targets[..2])
        {
            ApplyCurrent(target);
        }
        foreach (var target in targets[2..4])
        {
            var increase = delayed[target.Account.Id];
            var rate = increase.Effective(day, noReadings);
            Assert.Equal(15_000_000, rate.Upload);
            if (deliverBeforeReturn)
            {
                Apply(target, increase);
            }
        }

        for (var i = 6; i < 8; i++)
        {
            var profile = targets[i].Profile!;
            profile.Retiring = false;
            profile.RemoteGrantId = null;
            applied.Remove(targets[i].Account.Id);
        }
        TrafficDistribution.Allocate(history, grants);
        for (var i = 4; i < 8; i++)
        {
            if (targets[i].Profile is { } profile)
            {
                profile.RemoteGrantId = Guid.NewGuid();
                profile.Provisioned = true;
            }
            targets[i] = returning[i - 4];
        }
        TrafficDistribution.Allocate(history, grants);
        foreach (var target in targets[4..])
        {
            ApplyCurrent(target);
        }
        foreach (var target in targets[2..4])
        {
            Apply(target, delayed[target.Account.Id]);
            Confirm(target);
            TrafficDistribution.Allocate(history, grants);
        }
        for (var round = 0; round < 4; round++)
        {
            TrafficDistribution.Allocate(history, grants);
            foreach (var target in targets.Reverse())
            {
                ApplyCurrent(target);
            }
        }
        CheckFull();

        TrafficTarget Local(Guid device)
        {
            var row = new ProfileTrafficEntity { Id = Guid.NewGuid(), OwnerId = owner.Id, DeviceId = device };
            return new TrafficTarget(row, true, null);
        }

        TrafficTarget Remote(Guid device)
        {
            var target = Local(device);
            var profile = new PersonalProfileEntity
            {
                Id = target.Account.Id,
                DeviceId = device,
                RemoteGrantId = Guid.NewGuid(),
                Allowed = true,
                Provisioned = true,
                InterfaceId = "1"
            };
            return target with { Profile = profile };
        }

        void SetLimit(
            string scope,
            Guid id,
            long up,
            long down,
            long bytes = 0)
        {
            var limit = new TrafficLimits(true, up, down, bytes, QuotaAction: TrafficQuotaAction.Block);
            var key = new TrafficSubject(scope, id);
            var settings = JsonSerializer.Serialize(limit);
            rules[key] = new PersonalLimitEntity { Settings = settings };
        }

        TrafficCommand Plan(TrafficTarget target)
        {
            var grant = grants[target.Account.Id];
            return TrafficCommand.Read(grant.Command);
        }

        void ApplyCurrent(TrafficTarget target)
        {
            var command = Plan(target);
            Apply(target, command);
            Confirm(target);
        }

        void Confirm(TrafficTarget target)
        {
            var grant = grants[target.Account.Id];
            var command = applied[target.Account.Id];
            Assert.Equal(command.Sequence, grant.Sequence);
            grant.Confirmed = command.Encode();
            grant.Acknowledged = command.Sequence;
        }

        void Apply(TrafficTarget target, TrafficCommand command)
        {
            applied[target.Account.Id] = command;
            var rates = applied.ToDictionary(pair => pair.Key, pair => pair.Value.Effective(day, noReadings));
            var active = rates.Values.Where(rate => !rate.Blocked).ToArray();
            Assert.All(active, rate => Assert.True(rate.Upload > 0 && rate.Download > 0));
            var upload = active.Sum(rate => rate.Upload);
            var download = active.Sum(rate => rate.Download);
            var laptop = rates.Where(pair => laptopProfiles.Contains(pair.Key) && !pair.Value.Blocked)
                .Select(pair => pair.Value).ToArray();
            var deviceUpload = laptop.Sum(rate => rate.Upload);
            var deviceDownload = laptop.Sum(rate => rate.Download);
            if (rates.TryGetValue(targets[0].Account.Id, out var capped))
            {
                Assert.InRange(capped.Upload, 0, 20_000_000);
                Assert.InRange(capped.Download, 0, 8_000_000);
            }
            var total = applied.Values.SelectMany(plan => plan.Slices)
                .Where(slice => slice.Scope == "owner").Sum(slice => slice.Ceiling ?? 0);
            Assert.InRange(upload, 0, 100_000_000);
            Assert.InRange(download, 0, 80_000_000);
            Assert.InRange(deviceUpload, 0, 60_000_000);
            Assert.InRange(deviceDownload, 0, 40_000_000);
            Assert.InRange(total, 0, quota);
        }

        void CheckFull()
        {
            var rates = applied.Values.Select(plan => plan.Effective(day, noReadings)).ToArray();
            Assert.Equal(8, rates.Length);
            Assert.All(rates, rate => Assert.Equal(12_500_000, rate.Upload));
            var down = rates.Sum(rate => rate.Download);
            Assert.Equal(80_000_000, down);
        }
    }
}
