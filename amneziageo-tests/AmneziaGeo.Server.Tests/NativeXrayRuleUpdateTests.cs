using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class NativeXrayRuleUpdateTests
{
    [Theory]
    [InlineData(BalanceStrategy.Priority)]
    [InlineData(BalanceStrategy.Random)]
    [InlineData(BalanceStrategy.Best)]
    [InlineData(BalanceStrategy.RoundRobin)]
    [InlineData(BalanceStrategy.ClientAffinity)]
    [InlineData(BalanceStrategy.Weighted)]
    [InlineData(BalanceStrategy.LeastLoad)]
    public async Task SwitchesAndRecoversWithoutRestartingOrDoubleCounting(string strategy)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new Panel();
        await panel.StartAsync(ct).ConfigureAwait(false);
        var both = new[] { "east", "west" };
        var west = new[] { "west" };
        await panel.ApplyAsync(strategy, both, ct).ConfigureAwait(false);
        var starts = panel.Core.Starts;
        var initialTarget = panel.Core.Target;
        var current = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(current.Clients);
        var counter = "user>>>" + account.Email + ">>>traffic>>>uplink";
        var sample = new Dictionary<string, long> { [counter] = 100 };
        panel.Core.Usage = new NativeXrayUsage(sample, []);

        await panel.ApplyAsync(strategy, west, ct).ConfigureAwait(false);
        var tag = XrayRouteBuilder.MarkTag(0xa602);
        Assert.Equal(tag, panel.Core.Target);
        await panel.ApplyAsync(strategy, [], ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Held, panel.Core.Target);
        await panel.ApplyAsync(strategy, both, ct).ConfigureAwait(false);
        await panel.ApplyAsync(strategy, both, ct).ConfigureAwait(false);
        var expectedUpdates = strategy == BalanceStrategy.ClientAffinity && initialTarget == tag ? 2 : 3;
        Assert.Equal(expectedUpdates, panel.Core.Updates);
        Assert.Equal(initialTarget, panel.Core.Target);
        Assert.Equal(starts, panel.Core.Starts);

        var restored = await panel.Store.LoadAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(restored.Clients);
        Assert.Equal(100, client.Upload);
        var saved = JsonNode.DeepEquals(panel.Core.Routing, restored.Template["routing"]);
        Assert.True(saved);
    }

    [Theory]
    [InlineData("confirm")]
    [InlineData("command")]
    [InlineData("storage")]
    public async Task RestoresThePreviousRulesWhenTheSwitchIsNotCommitted(string failure)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new Panel();
        await panel.StartAsync(ct).ConfigureAwait(false);
        await panel.ApplyAsync(BalanceStrategy.Random, ["east", "west"], ct).ConfigureAwait(false);
        var starts = panel.Core.Starts;
        var previous = panel.Core.Routing;
        panel.Core.Failure = failure;
        if (failure == "storage")
        {
            const string reject = """
                CREATE TRIGGER reject_route BEFORE UPDATE ON XrayCore
                BEGIN SELECT RAISE(ABORT, 'reject route'); END;
                """;
            await panel.Bench.Db.Database.ExecuteSqlRawAsync(reject, ct).ConfigureAwait(false);
        }

        await Assert.ThrowsAsync<XrayFailure>(() =>
            panel.ApplyAsync(BalanceStrategy.Random, ["east"], ct)).ConfigureAwait(false);
        Assert.Equal(starts, panel.Core.Starts);
        Assert.Equal(2, panel.Core.Updates);
        var restored = await panel.Store.LoadAsync(ct).ConfigureAwait(false);
        var saved = JsonNode.DeepEquals(previous, restored.Template["routing"]);
        var running = JsonNode.DeepEquals(previous, panel.Core.Routing);
        Assert.True(saved);
        Assert.True(running);
    }

    private sealed class Panel : IDisposable
    {
        private readonly EphemeralDataProtectionProvider _protection = new();
        private readonly Guid _id = Guid.NewGuid();
        internal Bench Bench { get; } = new();
        internal CoreProcess Core { get; } = new();
        internal NativeXrayStore Store { get; }
        internal NativeXrayRuntime Runtime { get; }

        /// <summary>
        /// ctor
        /// </summary>
        internal Panel()
        {
            var health = new PanelHealth(string.Empty, Bench.DatabasePath);
            var updates = new ClientUpdateState();
            var local = new LocalComponents(Bench.Scopes, health, updates, NullLogger<LocalComponents>.Instance);
            Store = new NativeXrayStore(Bench.Scopes, _protection, NullLogger<NativeXrayStore>.Instance);
            Runtime = new NativeXrayRuntime(Core, Store, local, NullLogger<NativeXrayRuntime>.Instance);
        }

        internal async Task StartAsync(CancellationToken ct)
        {
            var engine = new NativeXrayInbounds(Runtime);
            var gate = new XrayInterfaceGate();
            var interfaces = new XrayInterfaceService(Bench.Db, engine, engine, gate, _protection,
                NullLogger<XrayInterfaceService>.Instance);
            var state = await Runtime.ReadAsync(ct).ConfigureAwait(false);
            var fields = new XrayInterfaceFields("Test", "127.0.0.1", 8443, "", "/x", "auto", "example.org:443",
                ["example.org"], ["0123"], null, "server.example.org", 443);
            var create = new XrayInterfaceRequest(_id, "create", state.PanelId, null, fields, false, null, null);
            await CommitAsync(create).ConfigureAwait(false);
            var inventory = await interfaces.ListAsync(true, ct).ConfigureAwait(false);
            var item = Assert.Single(inventory.Items);
            var enable = new XrayInterfaceRequest(_id, "switch", state.PanelId, item.InboundId,
                null, true, item.Revision, null);
            await CommitAsync(enable).ConfigureAwait(false);

            var clients = new NativeXrayClients(Runtime);
            var accounts = new XrayConfigurationService(Bench.Db, engine, clients, clients, engine, clients,
                _protection, Bench.Clock, gate, NullLogger<XrayConfigurationService>.Instance);
            var id = Guid.NewGuid();
            var account = new XrayConfigurationRequest(id, "Client", null);
            await accounts.CreateAsync(_id, account, ct).ConfigureAwait(false);

            async Task CommitAsync(XrayInterfaceRequest request)
            {
                var preview = await interfaces.PreviewAsync(request, ct).ConfigureAwait(false);
                var approved = request with { Revision = preview.Revision };
                await interfaces.ApplyAsync(approved, ct).ConfigureAwait(false);
            }
        }

        internal async Task ApplyAsync(string strategy, string[] live, CancellationToken ct)
        {
            var engine = new NativeXrayRouting(Runtime);
            var snapshot = await engine.ReadAsync(ct).ConfigureAwait(false);
            var state = await Runtime.ReadAsync(ct).ConfigureAwait(false);
            var row = Assert.Single(state.Inbounds);
            var inbound = new XrayRouteInbound(_id, "Test", row.Tag);
            var key = XrayRouteBuilder.Selector(_id);
            var files = new MemoryGeoFiles();
            var index = GeoIndex.Load([], files);
            var first = new OutboundConfig { Name = "east", Mark = 0xa601, Probe = "test" };
            var second = new OutboundConfig { Name = "west", Mark = 0xa602, Probe = "test" };
            var group = new Balancer { Name = "group", Strategy = strategy, Members = ["east", "west"] };
            var delays = new Dictionary<string, double> { ["east"] = 20, ["west"] = 40 };
            var rule = new RouteRule { Id = 7, Name = "Test", Outbound = "group" };
            var available = live.ToHashSet(StringComparer.Ordinal);
            var plan = RoutePlan.Build([rule], [first, second], index, [key],
                balancers: [group], alive: available, latencies: delays);
            var change = XrayRouteBuilder.Build(snapshot.Document, plan, [inbound], [], true, null, true);
            await engine.ReplaceAsync(snapshot, change, true, row.Tag, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            Runtime.Dispose();
            Bench.Dispose();
        }
    }

    private sealed class CoreProcess : IXrayCoreProcess, IXrayRuleUpdater
    {
        internal JsonNode? Routing { get; private set; }
        internal string? Target => (string?)Routing!["rules"]![1]!["outboundTag"];
        internal int Starts { get; private set; }
        internal int Updates { get; private set; }
        internal string? Failure { get; set; }
        internal NativeXrayUsage Usage { get; set; } = NativeXrayUsage.Empty;
        public string State => Running ? "running" : "stopped";
        public bool Running => Routing is not null;
        public int Port => 26711;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task ValidateAsync(string config, CancellationToken ct) => Task.CompletedTask;
        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) => Task.FromResult(Usage);

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Starts++;
            Routing = config is null ? null : JsonNode.Parse(config)!["routing"];
            Usage = NativeXrayUsage.Empty;
            return Task.CompletedTask;
        }

        public Task ReplaceRulesAsync(string document, CancellationToken ct)
        {
            Updates++;
            var json = JsonNode.Parse(document)!.AsObject();
            Assert.Single(json);
            Routing = json["routing"];
            if (Failure == "command")
            {
                Failure = null;
                throw new XrayFailure("xray-routing-unconfirmed");
            }
            return Task.CompletedTask;
        }

        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct)
        {
            var rule = Routing!["rules"]![0]!;
            var expected = "full:" + question.Host;
            var domain = (string?)rule["domain"]![0];
            Assert.Equal(expected, domain);
            var actual = (string)rule["outboundTag"]!;
            var tag = Failure == "confirm" ? XrayRouteBuilder.Block : actual;
            Failure = null;
            var answer = new XrayRouteResult(true, tag, []);
            return Task.FromResult(answer);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
