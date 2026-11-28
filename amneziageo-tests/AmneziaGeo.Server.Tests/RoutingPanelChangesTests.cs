using System.Net;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Dal.Exchange;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Exchange;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Tests;

public sealed class RoutingPanelChangesTests
{
    [Fact]
    public async Task UpgradeRetainsTheProxyOrderAndMigratesBothLegacyStrategies()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync().ConfigureAwait(false);
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261127153000_RoutingRows").ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Balancers (Name, Position, Strategy, Members, IsEnabled, CreatedUtc, UpdatedUtc)
            VALUES ('one', 1, 'round', 'direct, other', 1, '2026-11-28', '2026-11-28'),
                   ('two', 2, 'sticky', 'other, direct', 1, '2026-11-28', '2026-11-28');
            """).ConfigureAwait(false);
        await migrator.MigrateAsync().ConfigureAwait(false);
        var balances = new BalanceStore(db);
        var groups = await balances.ListAsync(default).ConfigureAwait(false);
        Assert.All(groups, group => Assert.Equal(BalanceStrategy.Priority, group.Strategy));
        Assert.Equal(["direct", "other"], groups[0].Members);
        Assert.Equal(["other", "direct"], groups[1].Members);
        Assert.True((await balances.MoveAsync(groups[1].Id, true, default).ConfigureAwait(false)).IsOk);
        Assert.Equal(["two", "one"], (await balances.ListAsync(default).ConfigureAwait(false)).Select(one => one.Name));

        var proxies = new TransportProxyStore(db);
        var first = await proxies.SaveAsync(0, new TransportProxyEntity { Name = "one" }, default).ConfigureAwait(false);
        var second = await proxies.SaveAsync(0, new TransportProxyEntity { Name = "two" }, default).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        Assert.True(await proxies.MoveAsync(second.Id, true, default).ConfigureAwait(false));
        var third = await proxies.SaveAsync(0, new TransportProxyEntity { Name = "three" }, default).ConfigureAwait(false);
        Assert.Equal([second.Id, first.Id, third.Id], (await proxies.ListAsync(default).ConfigureAwait(false)).Select(one => one.Id));
    }

    [Fact]
    public async Task DraggingLinkedServersKeepsTheDirectSlotAndRepeatingTheMoveKeepsTheOrder()
    {
        using var bench = new Bench();
        var db = bench.Db;
        var direct = await db.Outbounds.SingleAsync().ConfigureAwait(false);
        direct.Position = 2;
        var first = new OutboundEntity { Name = "first", Kind = OutboundKind.Wg, Position = 1, Mark = 0xA701 };
        var second = new OutboundEntity { Name = "second", Kind = OutboundKind.Wg, Position = 3, Mark = 0xA702 };
        var third = new OutboundEntity { Name = "third", Kind = OutboundKind.Wg, Position = 4, Mark = 0xA703 };
        db.Outbounds.AddRange(first, second, third);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.ChangeTracker.Clear();

        Assert.True((await bench.Outbounds.MoveAsync(first.Id, false, default, third.Id).ConfigureAwait(false)).IsOk);
        Assert.True((await bench.Outbounds.MoveAsync(first.Id, false, default, third.Id).ConfigureAwait(false)).IsOk);
        Assert.Equal(OutboundOutcome.Unknown,
            (await bench.Outbounds.MoveAsync(first.Id, false, default, direct.Id).ConfigureAwait(false)).Outcome);
        Assert.Equal([second.Id, direct.Id, third.Id, first.Id],
            (await bench.Outbounds.ListAsync(default).ConfigureAwait(false)).Select(one => one.Id));

        Assert.True((await bench.Outbounds.MoveAsync(first.Id, true, default, second.Id).ConfigureAwait(false)).IsOk);
        Assert.Equal([first.Id, direct.Id, second.Id, third.Id],
            (await bench.Outbounds.ListAsync(default).ConfigureAwait(false)).Select(one => one.Id));
    }

    [Fact]
    public async Task LocalDefaultsRetainExplicitBlocksAndResetOnlyTheSelectedRule()
    {
        using var bench = new Bench();
        var db = bench.Db;
        await db.Seeds.Where(one => one.Name == RouteDefaults.LocalKey).ExecuteDeleteAsync().ConfigureAwait(false);
        var rule = RouteDefaults.Fresh("Private IPv4 block") with { Action = RouteAction.Block };
        var saved = await bench.Rules.AddAsync(rule, default, new TrafficRule
        {
            Name = rule.Name, Targets = ["10.0.0.0/8"], DnsMode = TrafficDnsMode.Default,
        }).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        await bench.Rules.SeedLocalAsync(default).ConfigureAwait(false);
        await bench.Rules.SeedLocalAsync(default).ConfigureAwait(false);
        var rows = await bench.Rules.TableAsync(default).ConfigureAwait(false);
        Assert.Equal(2, rows.Count);
        var local = Assert.Single(rows, one => one.IsBundled);
        Assert.DoesNotContain("10.0.0.0/8", local.Targets);
        Assert.True(local.Position > saved.Record!.Position);
        Assert.True((await bench.Rules.SwitchAsync(local.Id, false, default).ConfigureAwait(false)).IsOk);
        var reset = await bench.Rules.ResetAsync(local.Id, default).ConfigureAwait(false);
        Assert.True(reset.IsOk, reset.Message);
        Assert.Equal(RouteDefaults.LocalNetworks, reset.Record!.Targets);
        Assert.Equal(RouteAction.Direct, reset.Record.Action);
        Assert.True(reset.Record.IsEnabled);
        Assert.True(reset.Record.IsBundled);

        var applied = RoutePlan.Build(await bench.Rules.TableAsync(default).ConfigureAwait(false), [],
            GeoIndex.Load([], new MemoryGeoFiles()), ["awg0"]);
        Assert.Equal(RouteProbe.Block, Test("10.2.3.4").Verdict);
        Assert.Equal(local.Id, Test("fd00::1").Leg!.Rule.Id);
        Assert.Null(Test("8.8.8.8").Leg);

        RouteVerdict Test(string address) => RouteProbe.Test(applied,
            new RouteQuery { Addresses = [IPAddress.Parse(address)], Inbound = "awg0", Port = 443 }, (_, _) => false);
    }

    [Fact]
    public async Task RoutingFilesKeepTheNewBalancerStrategiesAndAcceptTheOldOnes()
    {
        using var source = new Bench();
        using var target = new Bench();
        var ct = CancellationToken.None;
        foreach (var strategy in new[] { BalanceStrategy.Best, BalanceStrategy.Random })
        {
            var saved = await source.Balancers.AddAsync(BalanceDefaults.Fresh(strategy) with
            {
                Strategy = strategy, Members = ["direct"], Dns = ["9.9.9.9"],
            }, ct).ConfigureAwait(false);
            Assert.True(saved.IsOk);
        }

        var exported = await RoutingExport.TakeAsync(source.Rules, source.Presets, source.Geo, ct, source.Balancers).ConfigureAwait(false);
        var groups = exported.Balancers!.ToArray();
        var legacy = groups[0] with { Name = "old", Strategy = BalanceStrategy.Sticky, Position = 3 };
        var imported = RoutingFile.Read(RoutingExport.Text(exported with { Balancers = [.. groups, legacy] }));
        Assert.True(imported.IsOk, imported.Message);
        var plan = await RoutingImport.PlanAsync(imported.Doc!, target.Rules, target.Presets, target.Geo,
            target.Outbounds, target.Clients, ct, target.Balancers).ConfigureAwait(false);
        Assert.Equal(["best", "random", "old"], plan.NewBalancers);
        var applied = await RoutingImport.ApplyAsync(plan, target.Rules, target.Presets, target.Geo, ct, target.Balancers).ConfigureAwait(false);
        Assert.Empty(applied.Refused);
        var held = await target.Balancers.ListAsync(ct).ConfigureAwait(false);
        Assert.Equal(["best", "random", "priority"], held.Select(one => one.Strategy));
        Assert.All(held, one => Assert.Equal(["9.9.9.9"], one.Dns));
    }

    [Fact]
    public void BestUsesTheSameAvailableExitForTrafficAndDns()
    {
        var first = new OutboundConfig { Name = "first", Probe = "1.1.1.1", Mark = 0xA601, Dns = ["9.9.9.9"] };
        var second = new OutboundConfig { Name = "second", Probe = "1.1.1.1", Mark = 0xA602, Dns = ["8.8.8.8"] };
        var balancer = BalanceDefaults.Fresh("pool") with { Members = [first.Name, second.Name], Strategy = BalanceStrategy.Best };
        var rule = RouteDefaults.Fresh("rule") with { Id = 1, Outbound = balancer.Name };
        var index = GeoIndex.Load([], new MemoryGeoFiles());
        var times = new Dictionary<string, double> { [first.Name] = 20, [second.Name] = 10 };
        var plan = RoutePlan.Build([rule], [first, second], index, ["awg0"], balancers: [balancer], latencies: times);

        Assert.Equal(second.Mark, Assert.Single(plan.Legs).Mark);
        Assert.Equal(second.Mark, DnsExit.Way(balancer.Name, plan.Ways).Mark);
        Assert.Equal(first.Name, plan.Ways.Preferred(balancer, [first, second with { Probe = "9.9.9.9" }]).Name);
        Assert.Equal(first.Name, (plan.Ways with { Latencies = new Dictionary<string, double>() }).Preferred(balancer, [first, second]).Name);
        Assert.Equal(first.Name, DnsExit.Way(balancer.Name, plan.Ways with { Alive = new HashSet<string> { first.Name } }).Outbound);

        var random = balancer with { Strategy = BalanceStrategy.Random };
        var randomPlan = RoutePlan.Build([rule], [first, second], index, ["awg0"], balancers: [random]);
        Assert.Contains("numgen random mod 2", RouteRuleset.Text(randomPlan));
        Assert.Contains("meta mark != 0x00000000 ct mark set meta mark", RouteRuleset.Text(randomPlan));
        var picks = Enumerable.Range(0, 128).Select(_ => DnsExit.Way(random.Name, randomPlan.Ways).Outbound).ToArray();
        Assert.Contains(first.Name, picks);
        Assert.Contains(second.Name, picks);
    }
}
