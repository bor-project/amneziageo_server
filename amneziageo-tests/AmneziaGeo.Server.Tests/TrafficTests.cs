using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Traffic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public class TrafficTests
{
    private static readonly DateOnly Monday = new(2026, 9, 14);

    private static readonly DateTimeOffset Noon = new(2026, 9, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheFirstReadingOfAPeerCountsNothing()
    {
        var meter = new TrafficMeter(Monday);

        meter.Observe([new TrafficReading(1, 5000, 7000)], Noon);

        Assert.Equal(default, meter.Used(1));
        Assert.Equal(default, meter.Rate(1));
    }

    [Fact]
    public void ACounterThatGrewAddsWhatItGrewByAndHowFast()
    {
        var meter = new TrafficMeter(Monday);

        meter.Observe([new TrafficReading(1, 100, 200)], Noon);
        meter.Observe([new TrafficReading(1, 150, 260)], Noon.AddSeconds(2));

        Assert.Equal(new ClientUsage(50, 60), meter.Used(1));
        Assert.Equal(new TrafficRate(25, 30), meter.Rate(1));
    }

    [Fact]
    public void ACounterThatStartedOverIsCountedWhole()
    {
        var meter = new TrafficMeter(Monday);

        meter.Observe([new TrafficReading(1, 1000, 1000)], Noon);
        meter.Observe([new TrafficReading(1, 300, 40)], Noon.AddSeconds(2));

        Assert.Equal(new ClientUsage(300, 40), meter.Used(1));
    }

    [Fact]
    public void WhatAPeerMovedWhileThePanelWasDownCountsFromTheCountersWrittenLast()
    {
        var meter = new TrafficMeter(Monday);
        meter.Load([new TrafficDay(1, Monday, new ClientUsage(10, 20), new ClientUsage(100, 100))]);

        meter.Observe([new TrafficReading(1, 180, 150)], Noon);

        Assert.Equal(new ClientUsage(90, 70), meter.Used(1));
        Assert.Equal(default, meter.Rate(1));
    }

    [Fact]
    public void TheTrafficOfAnotherDayStaysOutOfToday()
    {
        var meter = new TrafficMeter(Monday);
        meter.Load([new TrafficDay(1, Monday.AddDays(-1), new ClientUsage(500, 500), new ClientUsage(100, 100))]);

        meter.Observe([new TrafficReading(1, 110, 100)], Noon);

        Assert.Equal(new ClientUsage(10, 0), meter.Used(1));
    }

    [Fact]
    public void ANewDayStartsWithNothingCounted()
    {
        var meter = new TrafficMeter(Monday);
        meter.Observe([new TrafficReading(1, 0, 0)], Noon);
        meter.Observe([new TrafficReading(1, 100, 100)], Noon.AddSeconds(2));

        meter.Turn(Monday.AddDays(1));
        var quiet = meter.Pending();
        meter.Observe([new TrafficReading(1, 130, 100)], Noon.AddSeconds(4));

        Assert.Empty(quiet);
        Assert.Equal(new ClientUsage(30, 0), meter.Used(1));
        Assert.Equal(Monday.AddDays(1), Assert.Single(meter.Pending()).Day);
    }

    [Fact]
    public void APeerThatIsGoneMovesNothingAndKeepsItsDay()
    {
        var meter = new TrafficMeter(Monday);
        meter.Observe([new TrafficReading(1, 0, 0)], Noon);
        meter.Observe([new TrafficReading(1, 100, 100)], Noon.AddSeconds(2));

        meter.Observe([], Noon.AddSeconds(4));

        Assert.Equal(default, meter.Rate(1));
        Assert.Equal(new ClientUsage(100, 100), meter.Used(1));
    }

    [Fact]
    public void ADayIsWrittenOnceUntilThePeerMovesAgain()
    {
        var meter = new TrafficMeter(Monday);
        meter.Observe([new TrafficReading(1, 0, 0)], Noon);
        var first = meter.Pending();
        meter.Written(first);

        meter.Observe([new TrafficReading(1, 0, 0)], Noon.AddSeconds(2));
        var still = meter.Pending();
        meter.Observe([new TrafficReading(1, 10, 0)], Noon.AddSeconds(4));

        Assert.Single(first);
        Assert.Empty(still);
        Assert.Equal(new ClientUsage(10, 0), Assert.Single(meter.Pending()).Used);
    }

    [Fact]
    public void AClientThePanelNoLongerHoldsIsForgotten()
    {
        var meter = new TrafficMeter(Monday);
        meter.Observe([new TrafficReading(1, 0, 0), new TrafficReading(2, 0, 0)], Noon);

        meter.Keep(new HashSet<long> { 2 });

        Assert.Equal(2, Assert.Single(meter.Pending()).ClientId);
    }

    [Fact]
    public void TheLimitCountsEachClientAlone()
    {
        var ledger = new TrafficLedger(new Clock(Noon));
        var milena = Client(1, 100);
        var phone = Client(2, 100);
        ledger.Observe([milena, phone], [new TrafficReading(1, 0, 0), new TrafficReading(2, 0, 0)], Noon);

        ledger.Observe([milena, phone], [new TrafficReading(1, 60, 60), new TrafficReading(2, 20, 20)], Noon.AddSeconds(2));

        Assert.True(ledger.IsSpent(milena));
        Assert.False(ledger.IsSpent(phone));
        Assert.Equal(new ClientUsage(20, 20), ledger.Of(phone).Used);
        Assert.Equal(new TrafficRate(10, 10), ledger.Of(phone).Rate);
    }

    [Fact]
    public void AClientWithoutALimitIsNeverSpent()
    {
        var ledger = new TrafficLedger(new Clock(Noon));
        var client = Client(1, 0);
        ledger.Observe([client], [new TrafficReading(1, 0, 0)], Noon);

        ledger.Observe([client], [new TrafficReading(1, ulong.MaxValue / 4, ulong.MaxValue / 4)], Noon.AddSeconds(2));

        Assert.False(ledger.IsSpent(client));
    }

    [Fact]
    public void TheDayTurnsAtMidnightOfTheHost()
    {
        var clock = new Clock(new DateTimeOffset(2026, 9, 14, 20, 30, 0, TimeSpan.Zero))
        {
            Zone = TimeZoneInfo.CreateCustomTimeZone("host", TimeSpan.FromHours(3), "host", "host"),
        };
        var ledger = new TrafficLedger(clock);
        var before = ledger.HostDay();

        clock.Pass(TimeSpan.FromHours(1));

        Assert.Equal(Monday, before);
        Assert.Equal(Monday.AddDays(1), ledger.HostDay());
    }

    [Fact]
    public async Task AClientThatUsedUpItsLimitComesOffTheInterfaceAndTheFile()
    {
        var folder = Directory.CreateTempSubdirectory("amneziageo-traffic-");
        try
        {
            var path = Path.Combine(folder.FullName, "awg1.conf");
            await File.WriteAllTextAsync(path, "[Interface]\nListenPort = 51820\n");
            var kernel = new Kernel();
            var network = new Ledger();
            network.Links.Add("awg1");
            var ledger = new TrafficLedger(new Clock(Noon));
            var spent = Client(1, 100) with { Name = "milena" };
            var fine = Client(2, 0) with { Name = "bogdan" };
            ledger.Observe([spent, fine], [new TrafficReading(1, 0, 0), new TrafficReading(2, 0, 0)], Noon);
            ledger.Observe([spent, fine], [new TrafficReading(1, 100, 100), new TrafficReading(2, 100, 100)], Noon.AddSeconds(2));
            var file = new InterfaceFile(new InterfaceFileOptions { Directory = folder.FullName });
            var host = new ClientHost(network, kernel, file, new Clock(Noon), ledger);

            var sync = await host.SyncAsync(Endpoint(), [spent, fine], [], CancellationToken.None);
            var text = await File.ReadAllTextAsync(path);

            Assert.True(sync.IsDone, sync.Message);
            Assert.Contains(kernel.Updates[0].Peers, peer => peer.PublicKey == spent.PublicKey && peer.Remove);
            Assert.Equal(new[] { fine.PublicKey }, kernel.Updates[1].Peers.Select(peer => peer.PublicKey));
            Assert.Contains("# bogdan", text, StringComparison.Ordinal);
            Assert.DoesNotContain("# milena", text, StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task TheLastDayOfEveryClientReadsBackWithTheCountersOfItsPeer()
    {
        using var bench = new Bench();
        var client = await ClientAsync(bench);
        var store = new TrafficStore(bench.Db);

        await store.SaveAsync(
            [new TrafficDay(client.Id, Monday.AddDays(-1), new ClientUsage(1, 2), new ClientUsage(3, 4))],
            CancellationToken.None);
        await store.SaveAsync(
            [new TrafficDay(client.Id, Monday, new ClientUsage(5, 6), new ClientUsage(7, 8))],
            CancellationToken.None);
        await store.SaveAsync(
            [new TrafficDay(client.Id, Monday, new ClientUsage(9, 10), new ClientUsage(11, 12))],
            CancellationToken.None);
        var latest = await store.LatestAsync(CancellationToken.None);

        Assert.Equal(
            new TrafficDay(client.Id, Monday, new ClientUsage(9, 10), new ClientUsage(11, 12)),
            Assert.Single(latest));
    }

    [Fact]
    public async Task LatestUsesEachClientsLastRecordedDateRegardlessOfInsertOrder()
    {
        using var bench = new Bench();
        var ct = TestContext.Current.CancellationToken;
        var first = await ClientAsync(bench).ConfigureAwait(false);
        var secondConfig = ClientDefaults.Fresh(first.ConfigId, "second") with { Address = ["10.8.0.3/32"] };
        var second = await bench.Clients.AddAsync(secondConfig, ct).ConfigureAwait(false);
        var secondId = second.Record!.Id;
        var idleConfig = ClientDefaults.Fresh(first.ConfigId, "idle") with { Address = ["10.8.0.4/32"] };
        var idle = await bench.Clients.AddAsync(idleConfig, ct).ConfigureAwait(false);
        Assert.NotNull(idle.Record);
        var store = new TrafficStore(bench.Db);
        var initial = await store.LatestAsync(ct).ConfigureAwait(false);
        Assert.Empty(initial);

        var earlier = Monday.AddDays(-7);
        var oldest = Monday.AddDays(-90);
        var firstUsed = new ClientUsage(13, 0);
        var firstSeen = new ClientUsage(123, 32);
        var lastFirst = new TrafficDay(first.Id, Monday, firstUsed, firstSeen);
        var secondSeen = new ClientUsage(0, 17);
        var lastSecond = new TrafficDay(secondId, earlier, default, secondSeen);
        var latest = new[] { lastSecond, lastFirst };
        await store.SaveAsync(latest, ct).ConfigureAwait(false);

        var high = new ClientUsage(999, 3000);
        var firstBackfill = new TrafficDay(first.Id, earlier, high, high);
        var secondBackfill = new TrafficDay(secondId, oldest, high, high);
        var backfill = new[] { firstBackfill, secondBackfill };
        await store.SaveAsync(backfill, ct).ConfigureAwait(false);
        bench.Db.ChangeTracker.Clear();

        var rows = await store.LatestAsync(ct).ConfigureAwait(false);
        var actual = rows.OrderBy(row => row.ClientId).ToArray();
        var expected = new[] { lastFirst, lastSecond };
        Assert.Equal(expected, actual);
        var tracked = bench.Db.ChangeTracker.Entries();
        Assert.Empty(tracked);
    }

    [Fact]
    public async Task HistoryClampsNegativeDaysAndSaturatesEachDirectionIndependently()
    {
        using var bench = new Bench();
        var ct = TestContext.Current.CancellationToken;
        var client = await ClientAsync(bench).ConfigureAwait(false);
        var store = new TrafficStore(bench.Db);
        var oldest = Monday.AddDays(-70);
        var invalid = new TrafficEntity { ClientId = client.Id, Day = oldest, Rx = -10, Tx = -20 };
        bench.Db.Traffic.Add(invalid);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);

        var firstDate = Monday.AddDays(-8);
        var middleDate = Monday.AddDays(-1);
        var large = new ClientUsage(long.MaxValue, long.MaxValue);
        var first = new TrafficDay(client.Id, firstDate, large, default);
        var middle = new TrafficDay(client.Id, middleDate, large, default);
        var remainder = new ClientUsage(100, 0);
        var last = new TrafficDay(client.Id, Monday, remainder, default);
        var days = new[] { last, first, middle };
        await store.SaveAsync(days, ct).ConfigureAwait(false);

        var baseline = new ClientUsage(100, 42);
        var reset = await store.ResetAsync(client.Id, baseline, Noon, ct).ConfigureAwait(false);
        Assert.True(reset);
        bench.Db.ChangeTracker.Clear();
        var totals = await store.HistoryAsync(ct).ConfigureAwait(false);
        var row = Assert.Single(totals);
        var tx = ulong.MaxValue - 1;
        var expected = new ClientUsage(ulong.MaxValue, tx);
        Assert.Equal(expected, row.Used);
        Assert.Equal(oldest, row.SinceDay);
        Assert.Equal(baseline, row.Reset);
        Assert.Equal(Noon, row.ResetUtc);
    }

    [Fact]
    public async Task LatestHonorsCancellationAndAllowsTheNextRead()
    {
        using var bench = new Bench();
        var store = new TrafficStore(bench.Db);
        var cancelled = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.LatestAsync(cancelled)).ConfigureAwait(false);

        var rows = await store.LatestAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        Assert.Empty(rows);
    }

    [Fact]
    public async Task TheTrafficOfAClientThatIsGoneIsNotWrittenAndLeavesWithIt()
    {
        using var bench = new Bench();
        var client = await ClientAsync(bench);
        var store = new TrafficStore(bench.Db);
        await store.SaveAsync(
            [new TrafficDay(client.Id, Monday, new ClientUsage(1, 1), new ClientUsage(1, 1))],
            CancellationToken.None);

        await bench.Clients.RemoveAsync(client.Id, CancellationToken.None);
        await store.SaveAsync(
            [new TrafficDay(client.Id + 100, Monday, new ClientUsage(1, 1), new ClientUsage(1, 1))],
            CancellationToken.None);

        Assert.Empty(await store.LatestAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ALimitBelowNothingIsRefused()
    {
        using var bench = new Bench();
        var owner = await ClientAsync(bench);

        var refused = await bench.Clients.ChangeAsync(owner.Id, owner with { DailyLimit = -1 }, CancellationToken.None);

        Assert.Equal("bad-client-limit", refused.Code);
    }

    [Fact]
    public void ARequestWithoutALimitKeepsTheOneTheClientHeld()
    {
        var held = ClientDefaults.Fresh(1, "milena") with { DailyLimit = 1000 };
        var request = new ClientRequest(1, "milena", held.PrivateKey, null, null, ["10.8.0.2/32"], true, null);

        Assert.Equal(1000, ClientAnswers.Draft(request, held).DailyLimit);
        Assert.Equal(0, ClientAnswers.Draft(request, null).DailyLimit);
        Assert.Equal(5, ClientAnswers.Draft(request with { DailyLimit = 5 }, held).DailyLimit);
    }

    [Fact]
    public void ARequestThatStillNamesRoutingIsReadWithoutIt()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        var client = System.Text.Json.JsonSerializer.Deserialize<ClientRequest>(
            "{\"configId\":1,\"name\":\"milena\",\"isEnabled\":true,\"inbound\":\"server\",\"routing\":\"off\"}", web);
        var template = System.Text.Json.JsonSerializer.Deserialize<TemplateRequest>(
            "{\"name\":\"phones\",\"entries\":[\"0.0.0.0/0\"],\"routing\":false,\"presets\":[3]}", web);

        Assert.Equal("milena", client?.Name);
        Assert.Equal("server", client?.Inbound);
        Assert.Equal("phones", template?.Name);
        Assert.Equal([3L], template?.Presets);
    }

    [Fact]
    public async Task TheMeterTakesOffAClientThatUsedUpItsLimitAndLaysItBackTheNextDay()
    {
        using var bench = new Bench(now: new DateTimeOffset(2026, 9, 14, 23, 59, 50, TimeSpan.Zero));
        var client = await ClientAsync(bench, 1000);
        var kernel = new Kernel();
        var network = new Ledger();
        network.Links.Add("awg1");
        var ledger = new TrafficLedger(bench.Clock);
        var file = new InterfaceFile(new InterfaceFileOptions { KeepFile = false });
        var host = new ClientHost(network, kernel, file, bench.Clock, ledger);
        var meter = new ClientMeter(bench.Scopes, kernel, host, ledger, bench.Clock, NullLogger<ClientMeter>.Instance);

        kernel.Hold(Device(client.PublicKey, 0, 0));
        await meter.MeasureAsync(CancellationToken.None);
        kernel.Hold(Device(client.PublicKey, 600, 600));
        bench.Clock.Pass(TimeSpan.FromSeconds(2));
        await meter.MeasureAsync(CancellationToken.None);
        var cut = Laid(kernel, client.PublicKey, true);
        var spent = ledger.IsSpent(client);

        kernel.Updates.Clear();
        bench.Clock.Pass(TimeSpan.FromSeconds(10));
        await meter.MeasureAsync(CancellationToken.None);
        var back = Laid(kernel, client.PublicKey, false);
        var written = await new TrafficStore(bench.Db).LatestAsync(CancellationToken.None);

        Assert.True(cut);
        Assert.True(spent);
        Assert.False(ledger.IsSpent(client));
        Assert.True(back);
        Assert.Equal(
            new TrafficDay(client.Id, Monday, new ClientUsage(600, 600), new ClientUsage(600, 600)),
            Assert.Single(written));
    }

    [Fact]
    public async Task TheMeterReadsAnInterfaceOnlyOnceItHoldsClients()
    {
        using var bench = new Bench();
        var endpoint = (await bench.Configs.AddAsync(
            ConfigDefaults.Fresh("awg1") with { Address = ["10.8.0.1/24"] },
            CancellationToken.None)).Record!;
        var kernel = new Kernel();
        kernel.Hold(new AwgDevice { Name = "awg1" });
        var ledger = new TrafficLedger(bench.Clock);
        var host = new ClientHost(new Ledger(), kernel, new InterfaceFile(new InterfaceFileOptions { KeepFile = false }), bench.Clock, ledger);
        var meter = new ClientMeter(bench.Scopes, kernel, host, ledger, bench.Clock, NullLogger<ClientMeter>.Instance);

        await meter.MeasureAsync(CancellationToken.None);
        var empty = kernel.Asked.Count;
        await bench.Clients.AddAsync(
            ClientDefaults.Fresh(endpoint.Id, "milena") with { Address = ["10.8.0.2/32"] },
            CancellationToken.None);
        bench.Clock.Pass(TimeSpan.FromSeconds(2));
        await meter.MeasureAsync(CancellationToken.None);

        Assert.Equal(0, empty);
        Assert.Equal(["awg1"], kernel.Asked);
    }

    [Fact]
    public async Task TheMeterThatKnowsTheVersionOfTheDataTakesAClientAddedSinceItsLastRound()
    {
        using var bench = new Bench();
        var endpoint = (await bench.Configs.AddAsync(
            ConfigDefaults.Fresh("awg1") with { Address = ["10.8.0.1/24"] },
            CancellationToken.None)).Record!;
        var kernel = new Kernel();
        kernel.Hold(new AwgDevice { Name = "awg1" });
        var ledger = new TrafficLedger(bench.Clock);
        var host = new ClientHost(new Ledger(), kernel, new InterfaceFile(new InterfaceFileOptions { KeepFile = false }), bench.Clock, ledger);
        using var scope = bench.Scopes.CreateScope();
        var version = scope.ServiceProvider.GetRequiredService<DatabaseVersion>();
        var meter = new ClientMeter(bench.Scopes, kernel, host, ledger, bench.Clock, NullLogger<ClientMeter>.Instance, version);

        await meter.MeasureAsync(CancellationToken.None);
        bench.Clock.Pass(TimeSpan.FromSeconds(2));
        await meter.MeasureAsync(CancellationToken.None);
        var empty = kernel.Asked.Count;
        await bench.Clients.AddAsync(
            ClientDefaults.Fresh(endpoint.Id, "milena") with { Address = ["10.8.0.2/32"] },
            CancellationToken.None);
        bench.Clock.Pass(TimeSpan.FromSeconds(2));
        await meter.MeasureAsync(CancellationToken.None);

        Assert.Equal(0, empty);
        Assert.Equal(["awg1"], kernel.Asked);
    }

    private static TunnelClient Client(long id, long limit) =>
        ClientDefaults.Fresh(1, $"client{id}") with
        {
            Id = id,
            DailyLimit = limit,
            Address = [$"10.8.0.{id + 1}/32"],
        };

    private static ServerConfig Endpoint() =>
        ConfigDefaults.Fresh("awg1") with { Id = 1, Address = ["10.8.0.1/24"] };

    private static AwgDevice Device(string key, ulong rx, ulong tx) => new()
    {
        Name = "awg1",
        Peers = [new AwgPeer { PublicKey = key, RxBytes = rx, TxBytes = tx }],
    };

    private static bool Laid(Kernel kernel, string key, bool removed) =>
        kernel.Updates.SelectMany(update => update.Peers).Any(peer => peer.PublicKey == key && peer.Remove == removed);

    private static async Task<TunnelClient> ClientAsync(Bench bench, long limit = 0)
    {
        var endpoint = await bench.Configs.AddAsync(
            ConfigDefaults.Fresh("awg1") with { Address = ["10.8.0.1/24"] },
            CancellationToken.None);
        var added = await bench.Clients.AddAsync(
            ClientDefaults.Fresh(endpoint.Record!.Id, "milena") with
            {
                Address = ["10.8.0.2/32"],
                DailyLimit = limit,
            },
            CancellationToken.None);

        return added.Record!;
    }
}
