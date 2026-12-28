using System.Net;
using System.Net.Http.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Balancers;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Dal.Exchange;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Exchange;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed class BalancerWeightTests
{
    [Fact]
    public async Task MigrationPreservesExistingRowsAndRefusesToDiscardActiveWeights()
    {
        const string previous = "20261228160000_PersonalDelegation";
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var group = new Balancer { Name = "pool", Members = ["west", "east"], Strategy = BalanceStrategy.Random };
        var created = await bench.Balancers.AddAsync(group, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var id = created.Record!.Id;
        var legacy = await LegacyDatabase.FromAsync(bench.Db, previous).ConfigureAwait(false);
        await using var release = legacy.ConfigureAwait(false);
        await legacy.MigrateAsync().ConfigureAwait(false);
        var store = new BalanceStore(legacy.Db);
        var updated = await store.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(updated);
        Assert.Equal(group.Members, updated.Members);
        Assert.Equal(group.Strategy, updated.Strategy);
        Assert.Empty(updated.Weights);
        var weighted = group with
        {
            Strategy = BalanceStrategy.Weighted,
            Weights = new Dictionary<string, int> { ["west"] = 9 },
        };
        var saved = await store.ChangeAsync(id, weighted, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var refused = await Assert.ThrowsAsync<SqliteException>(() => legacy.MigrateAsync(previous)).ConfigureAwait(false);
        Assert.Equal(19, refused.SqliteErrorCode);
        var retained = await store.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(retained);
        Assert.Equal(9, retained.Weights["west"]);
        var reset = await store.ChangeAsync(id, group, ct).ConfigureAwait(false);
        Assert.True(reset.IsOk, reset.Message);
        await legacy.MigrateAsync(previous).ConfigureAwait(false);
        await legacy.MigrateAsync().ConfigureAwait(false);
        var pending = legacy.Db.Database.HasPendingModelChanges();
        Assert.False(pending);
    }

    [Fact]
    public async Task ApiPersistsByNameAndDropsWeightsWhenLeavingTheStrategy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var app = RoutingEndpointTests.CreateApp(bench, 0);
        await using var release = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        try
        {
            var url = app.Urls.Single() + "/api/";
            var address = new Uri(url);
            using var api = new HttpClient { BaseAddress = address };
            var members = new[] { "east", "west", "direct" };
            var weights = new Dictionary<string, int> { ["east"] = 100, ["west"] = 2 };
            var draft = new BalanceRequest("pool", false, BalanceStrategy.Weighted, members, Weights: weights);
            using var created = await api.PostAsJsonAsync("balancers", draft, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var group = await created.Content.ReadFromJsonAsync<BalanceResponse>(ct).ConfigureAwait(false);
            Assert.NotNull(group);
            Assert.Equal(100, group.Weights["east"]);
            Assert.Equal(2, group.Weights["west"]);

            var path = $"balancers/{group.Id}";
            var invalid = draft with { Weights = new Dictionary<string, int> { ["west"] = 101 } };
            using var refused = await api.PutAsJsonAsync(path, invalid, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var failure = await refused.Content.ReadFromJsonAsync<Failure>(ct).ConfigureAwait(false);
            Assert.Equal("bad-weight", failure?.Error);

            var changed = draft with { Members = ["direct", "west"], Weights = null };
            using var updated = await api.PutAsJsonAsync(path, changed, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var retained = await api.GetFromJsonAsync<BalanceResponse>(path, ct).ConfigureAwait(false);
            Assert.NotNull(retained);
            Assert.Equal(changed.Members, retained.Members);
            var weight = Assert.Single(retained.Weights);
            Assert.Equal("west", weight.Key);
            Assert.Equal(2, weight.Value);
            var plain = changed with { Strategy = BalanceStrategy.RoundRobin };
            using var switched = await api.PutAsJsonAsync(path, plain, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
            var current = await api.GetFromJsonAsync<BalanceResponse>(path, ct).ConfigureAwait(false);
            Assert.NotNull(current);
            Assert.Equal(plain.Strategy, current.Strategy);
            Assert.Empty(current.Weights);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData(BalanceStrategy.Weighted, "east", 0, "bad-weight")]
    [InlineData(BalanceStrategy.Weighted, "east", -1, "bad-weight")]
    [InlineData(BalanceStrategy.Weighted, "west", 101, "bad-weight")]
    [InlineData(BalanceStrategy.Weighted, "West", 10, "bad-weight-member")]
    [InlineData(BalanceStrategy.ClientAffinity, "west", 10, "unexpected-weights")]
    public void InvalidWeightsAreRefusedInTheModelAndInRoutingFiles(
        string strategy,
        string member,
        int weight,
        string error)
    {
        var weights = new Dictionary<string, int> { [member] = weight };
        var members = new[] { "east", "west" };
        var block = new BalancerBlock("pool", 1, true, strategy, members, []) { Weights = weights };
        var draft = block.Draft();
        var issue = BalanceRules.Check(draft);
        Assert.Equal(error, issue?.Code);
        var doc = new RoutingDoc(RoutingFile.FormatTag, RoutingFile.CurrentVersion, [], [], [], [])
        {
            Balancers = [block],
        };
        var text = RoutingExport.Text(doc);
        var read = RoutingFile.Read(text);
        Assert.False(read.IsOk);
    }

    [Fact]
    public void RoutingFilesCannotSplitOneWeightedMemberIntoMultipleNames()
    {
        var weights = new Dictionary<string, int> { ["east,west"] = 5 };
        var members = new[] { "east,west" };
        var block = new BalancerBlock("pool", 1, true, BalanceStrategy.Weighted, members, []) { Weights = weights };
        var doc = new RoutingDoc(RoutingFile.FormatTag, RoutingFile.CurrentVersion, [], [], [], [])
        {
            Balancers = [block],
        };
        var text = RoutingExport.Text(doc);
        var read = RoutingFile.Read(text);
        Assert.False(read.IsOk);
    }

    [Fact]
    public async Task RoutingFilesPreserveStrategiesAndDetachedMemberWeights()
    {
        using var source = new Bench();
        using var target = new Bench();
        var ct = TestContext.Current.CancellationToken;
        var strategies = new[]
        {
            BalanceStrategy.RoundRobin, BalanceStrategy.ClientAffinity, BalanceStrategy.Weighted, BalanceStrategy.LeastLoad,
        };
        foreach (var strategy in strategies)
        {
            var group = new Balancer { Name = strategy, Members = ["peer", "backup"], Strategy = strategy };
            if (strategy == BalanceStrategy.Weighted)
            {
                group = group with { Weights = new Dictionary<string, int> { ["backup"] = 25 } };
            }
            var saved = await source.Balancers.AddAsync(group, ct).ConfigureAwait(false);
            Assert.True(saved.IsOk, saved.Message);
        }

        var doc = await RoutingExport.TakeAsync(source.Rules, source.Presets, source.Geo, ct, source.Balancers).ConfigureAwait(false);
        var text = RoutingExport.Text(doc);
        var read = RoutingFile.Read(text);
        Assert.True(read.IsOk, read.Message);
        var plan = await RoutingImport.PlanAsync(read.Doc!, target.Rules, target.Presets, target.Geo,
            target.Outbounds, target.Clients, ct, target.Balancers).ConfigureAwait(false);
        var result = await RoutingImport.ApplyAsync(plan, target.Rules, target.Presets, target.Geo,
            ct, target.Balancers).ConfigureAwait(false);
        Assert.Empty(result.Refused);
        var restored = await target.Balancers.ListAsync(ct).ConfigureAwait(false);
        var actual = restored.Select(one => one.Strategy);
        Assert.Equal(strategies, actual);
        var weighted = Assert.Single(restored, one => one.Strategy == BalanceStrategy.Weighted);
        var first = weighted.WeightOf("peer");
        var second = weighted.WeightOf("backup");
        Assert.Equal(1, first);
        Assert.Equal(25, second);
    }

    [Fact]
    public async Task OutboundRenameAndRemovalFollowTheOriginalMember()
    {
        using var bench = new Bench();
        var ct = TestContext.Current.CancellationToken;
        var peer = OutboundDefaults.Fresh("peer");
        var tunnel = OutboundDefaults.Fresh("east") with
        {
            Host = "vpn.example.test", PeerKey = peer.PublicKey, Address = ["10.8.0.2/32"], IsEnabled = false,
        };
        var added = await bench.Outbounds.AddAsync(tunnel, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var xray = new OutboundConfig
        {
            Name = "xray0", Kind = OutboundKind.Xray, Host = "vpn.example.test", Port = 443, Mtu = 1400,
            Probe = ProbeDefaults.Address, ProbeEvery = ProbeDefaults.Every, XrayCredential = "protected-profile",
            IsEnabled = false,
        };
        var linked = await bench.Outbounds.AddAsync(xray, ct).ConfigureAwait(false);
        Assert.True(linked.IsOk, linked.Message);
        var group = new Balancer
        {
            Name = "pool", Members = ["east", xray.Name], Strategy = BalanceStrategy.Weighted,
            Weights = new Dictionary<string, int> { ["east"] = 5, [xray.Name] = 3 },
            ProxyChoices = new Dictionary<string, string> { ["east"] = "", [xray.Name] = "" },
        };
        var saved = await bench.Balancers.AddAsync(group, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var id = saved.Record!.Id;
        var renamed = tunnel with { Name = "west" };
        var changed = await bench.Outbounds.ChangeAsync(added.Record!.Id, renamed, ct).ConfigureAwait(false);
        Assert.True(changed.IsOk, changed.Message);
        var moved = await bench.Balancers.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(moved);
        Assert.Equal(5, moved.Weights["west"]);
        Assert.Equal("", moved.ProxyChoices["west"]);
        Assert.DoesNotContain("east", moved.Weights.Keys);
        await bench.Balancers.HoldAsync("west", [], ct).ConfigureAwait(false);
        var retained = await bench.Balancers.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(retained);
        Assert.Empty(retained.ProxyChoices);
        var weight = Assert.Single(retained.Weights);
        Assert.Equal(xray.Name, weight.Key);
        Assert.Equal(3, weight.Value);
    }

    [Fact]
    public void ClientRevisionsFollowEffectiveWeightsInMemberOrder()
    {
        var group = new Balancer { Name = "pool", Members = ["east", "west"], Strategy = BalanceStrategy.Weighted };
        var implicitOne = group with { Weights = new Dictionary<string, int> { ["east"] = 3 } };
        var explicitOne = group with { Weights = new Dictionary<string, int> { ["west"] = 1, ["east"] = 3 } };
        var changed = group with { Weights = new Dictionary<string, int> { ["east"] = 2 } };
        var original = Revision(implicitOne);
        var same = Revision(explicitOne);
        var different = Revision(changed);
        Assert.Equal(original, same);
        Assert.NotEqual(original, different);
    }

    private static string Revision(Balancer group)
    {
        var client = new TunnelClient { Name = "peer" };
        var endpoint = ConfigDefaults.Fresh("awg0");
        var rule = new RouteRule { Name = "through", Action = RouteAction.Out, Outbound = group.Name };
        var leg = new RouteLeg(rule, RouteExit.None, [], [], [], [], [], null);
        var ways = new RouteWays([], [group], null);
        var plan = new RoutePlan([leg], []) { Ways = ways };
        var revision = new ClientRoutingRevision(plan, [], []);
        return revision.Of(client, endpoint);
    }
}
#pragma warning restore xUnit1030
