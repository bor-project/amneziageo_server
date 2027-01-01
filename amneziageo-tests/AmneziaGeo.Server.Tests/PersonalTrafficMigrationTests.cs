using System.Globalization;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalTrafficUpgradeKeepsAwgDaysAndOnlyAddsTheNextDelta()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await TrafficDevicesAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var id = pair.Phone.Awg;
        var profile = await db.PersonalProfiles.AsNoTracking().SingleAsync(p => p.Id == id, ct).ConfigureAwait(false);
        var binding = profile.BindingId!;
        var peerId = long.Parse(binding, CultureInfo.InvariantCulture);
        var now = bench.Clock.Now;
        var yesterday = now.AddDays(-1);
        var date = DateOnly.FromDateTime(yesterday.UtcDateTime);
        var day = new TrafficEntity { ClientId = peerId, Day = date, Rx = 100, Tx = 200, SeenRx = 700, SeenTx = 800 };
        var period = new TrafficPeriodEntity
        {
            ClientId = peerId, Period = "month", Generation = "before",
            SeenRx = 700, SeenTx = 800, Rx = 100, Tx = 200,
            StartedUtc = yesterday, EndsUtc = now, ObservedUtc = yesterday
        };
        db.Traffic.Add(day);
        db.TrafficPeriods.Add(period);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var previous = await LegacyDatabase.FromAsync(db, "20261228170000_BalancerWeights").ConfigureAwait(false);
        await using var release = previous.ConfigureAwait(false);
        await previous.UpgradeAsync(ct).ConfigureAwait(false);
        await previous.UpgradeAsync(ct).ConfigureAwait(false);
        var reading = new PersonalMeterReading(
            id, profile.DeviceId, null, null, profile.Generation, binding, 702, 805, now)
        {
            CounterGeneration = "before"
        };
        await TrafficCollection.RecordAsync(previous.Db, [reading], ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(previous.Db, pair.OwnerId, now, ct).ConfigureAwait(false);
        var amount = history.Amount(id);
        var today = TrafficHistory.Day(now);
        var added = history.Amount(id, today);
        Assert.Equal(102, amount.Upload);
        Assert.Equal(205, amount.Download);
        Assert.Equal(7, added.Bytes);
        var old = await previous.Db.TrafficPeriods.SingleAsync(p => p.ClientId == peerId, ct).ConfigureAwait(false);
        Assert.Equal(700, old.SeenRx);
        Assert.Equal(800, old.SeenTx);
    }
}
