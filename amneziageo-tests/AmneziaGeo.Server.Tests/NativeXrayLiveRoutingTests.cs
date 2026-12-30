using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class NativeXrayLiveRoutingTests
{
    private const string Inbound = "managed";
    private const string Loopback = "127.0.0.1";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SwitchesLiveRoutesAndRollsBackWithoutClosingAnAdjacentStream(bool extended)
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var limit = TimeSpan.FromSeconds(60);
        timeout.CancelAfter(limit);
        var ct = timeout.Token;

        using var target = Listen();
        using var destination = Listen();
        using var managed = Listen();
        using var adjacent = Listen();
        var targetPort = PortOf(target);
        var destinationPort = PortOf(destination);
        var inboundPort = PortOf(managed);
        var streamPort = PortOf(adjacent);
        var options = new ConfigurationManager { ["Xray:Executable"] = binary };
        var native = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var core = new LoopbackCore(native, streamPort, destinationPort);
        await using var disposal = core.ConfigureAwait(false);
        var apiPort = core.Port;
        Assert.NotEqual(inboundPort, apiPort);
        Assert.NotEqual(streamPort, apiPort);

        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        var store = new NativeXrayStore(bench.Scopes, protection, NullLogger<NativeXrayStore>.Instance);
        var state = Initial(inboundPort, targetPort);
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var health = new PanelHealth(string.Empty, bench.DatabasePath);
        var updates = new ClientUpdateState();
        var local = new LocalComponents(bench.Scopes, health, updates, NullLogger<LocalComponents>.Instance);
        using var runtime = new NativeXrayRuntime(core, store, local, NullLogger<NativeXrayRuntime>.Instance);
        var engine = new NativeXrayRouting(runtime);
        var id = Guid.NewGuid();
        var inbound = new XrayRouteInbound(id, Inbound, Inbound);
        var test = new XrayRouteQuestion(Inbound, Loopback, true, destinationPort, "tcp", "");
        var both = new[] { "east", "west" };
        var east = XrayRouteBuilder.MarkTag(0xa601);
        var west = XrayRouteBuilder.MarkTag(0xa602);
        var name = Path.GetFileNameWithoutExtension(binary!);
        var existing = ProcessIds(name);
        managed.Stop();
        adjacent.Stop();
        var initial = extended ? BalanceStrategy.Weighted : BalanceStrategy.Priority;
        await ApplyAsync(initial, both).ConfigureAwait(false);
        var fromBlockedPort = test with { SourcePort = 49152 };
        var blocked = await engine.TestAsync(state.PanelId, fromBlockedPort, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Block, blocked.Outbound);
        var started = ProcessIds(name);
        started.ExceptWith(existing);
        var pid = Assert.Single(started);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, streamPort, ct).ConfigureAwait(false);
        using var stream = client.GetStream();
        var greeting = new byte[] { 1 };
        await stream.WriteAsync(greeting, ct).ConfigureAwait(false);
        using var accepted = await destination.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var peer = accepted.GetStream();
        var first = new byte[1];
        await peer.ReadExactlyAsync(first, ct).ConfigureAwait(false);
        Assert.Equal(greeting, first);
        var sequence = (byte)1;

        if (extended)
        {
            var picked = new HashSet<string>();
            for (var index = 0; index < 64; index++)
            {
                var response = await engine.TestAsync(state.PanelId, test, ct).ConfigureAwait(false);
                picked.Add(response.Outbound);
            }
            Assert.Equal(4, picked.Count);
            var firstSlot = XrayBalanceSlots.SlotTag(0xa602, 0);
            var nextSlot = XrayBalanceSlots.SlotTag(0xa601, 1);
            await ApplyAsync(BalanceStrategy.RoundRobin, both).ConfigureAwait(false);
            await CheckAsync([firstSlot]).ConfigureAwait(false);
            await CheckAsync([nextSlot]).ConfigureAwait(false);
            await CheckAsync([firstSlot]).ConfigureAwait(false);
            await ApplyAsync(BalanceStrategy.RoundRobin, ["west"]).ConfigureAwait(false);
            await CheckAsync([west]).ConfigureAwait(false);
            await ApplyAsync(BalanceStrategy.RoundRobin, []).ConfigureAwait(false);
            await CheckAsync([XrayRouteBuilder.Held]).ConfigureAwait(false);
            await ApplyAsync(BalanceStrategy.RoundRobin, both).ConfigureAwait(false);
            await CheckAsync([firstSlot]).ConfigureAwait(false);
            await ApplyAsync(BalanceStrategy.ClientAffinity, both).ConfigureAwait(false);
            var bound = await engine.TestAsync(state.PanelId, test, ct).ConfigureAwait(false);
            Assert.Contains(bound.Outbound, new[] { east, west });
            await CheckAsync([bound.Outbound]).ConfigureAwait(false);
            await ApplyAsync(BalanceStrategy.LeastLoad, both).ConfigureAwait(false);
            await CheckAsync([west]).ConfigureAwait(false);
            await ApplyAsync(BalanceStrategy.Priority, both).ConfigureAwait(false);
        }

        await CheckAsync([east]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Priority, ["west"]).ConfigureAwait(false);
        await CheckAsync([west]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Priority, both).ConfigureAwait(false);
        await CheckAsync([east]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Best, both).ConfigureAwait(false);
        await CheckAsync([west]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Random, both).ConfigureAwait(false);
        await CheckAsync([east, west]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Random, ["east"]).ConfigureAwait(false);
        await CheckAsync([east]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Random, []).ConfigureAwait(false);
        await CheckAsync([XrayRouteBuilder.Held]).ConfigureAwait(false);
        await ApplyAsync(BalanceStrategy.Random, both).ConfigureAwait(false);
        await CheckAsync([east, west]).ConfigureAwait(false);
        var baseline = await ApplyAsync(BalanceStrategy.Priority, both).ConfigureAwait(false);

        const string reject = """
            CREATE TRIGGER reject_route BEFORE UPDATE ON XrayCore
            BEGIN SELECT RAISE(ABORT, 'reject route'); END;
            """;
        await bench.Db.Database.ExecuteSqlRawAsync(reject, ct).ConfigureAwait(false);
        var error = await Assert.ThrowsAsync<XrayFailure>(() =>
            ApplyAsync(BalanceStrategy.Priority, ["west"])).ConfigureAwait(false);
        Assert.Equal("xray-settings", error.Code);
        await CheckAsync([east]).ConfigureAwait(false);
        var probe = new XrayRouteQuestion(Inbound, baseline.Probe, false, 443, "tcp", "");
        var confirmed = await engine.TestAsync(state.PanelId, probe, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Probe, confirmed.Outbound);
        var stored = await store.LoadAsync(ct).ConfigureAwait(false);
        var same = JsonNode.DeepEquals(baseline.Template, stored.Template);
        Assert.True(same);

        async Task<XrayRouteChange> ApplyAsync(string strategy, string[] live)
        {
            var current = await engine.ReadAsync(ct).ConfigureAwait(false);
            var change = Routes(current, inbound, strategy, live);
            Assert.Empty(change.Issues);
            await engine.ReplaceAsync(current, change, true, Inbound, ct).ConfigureAwait(false);
            return change;
        }

        async Task CheckAsync(string[] expected)
        {
            var result = await engine.TestAsync(state.PanelId, test, ct).ConfigureAwait(false);
            Assert.True(result.Matched);
            Assert.Contains(result.Outbound, expected);
            var processes = ProcessIds(name);
            Assert.Contains(pid, processes);
            Assert.Equal(1, core.Starts);
            sequence++;
            var payload = new[] { sequence };
            var read = new byte[1];
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await peer.ReadExactlyAsync(read, ct).ConfigureAwait(false);
            Assert.Equal(payload, read);
            await peer.WriteAsync(read, ct).ConfigureAwait(false);
            await stream.ReadExactlyAsync(read, ct).ConfigureAwait(false);
            Assert.Equal(payload, read);
        }
    }

    [Fact]
    public async Task ConfirmsAddressChangesWithoutResolvingTheRevisionDomain()
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var limit = TimeSpan.FromSeconds(30);
        timeout.CancelAfter(limit);
        var ct = timeout.Token;

        using var resolver = Listen();
        using var target = Listen();
        using var managed = Listen();
        using var adjacent = Listen();
        var dns = resolver.LocalEndpoint.ToString()!;
        var targetPort = PortOf(target);
        var inboundPort = PortOf(managed);
        var streamPort = PortOf(adjacent);
        var options = new ConfigurationManager { ["Xray:Executable"] = binary };
        var native = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var core = new LoopbackCore(native, streamPort, targetPort);
        await using var disposal = core.ConfigureAwait(false);
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        var store = new NativeXrayStore(bench.Scopes, protection, NullLogger<NativeXrayStore>.Instance);
        var state = Initial(inboundPort, targetPort);
        state.Template["routing"]!["domainStrategy"] = "IPOnDemand";
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var health = new PanelHealth(string.Empty, bench.DatabasePath);
        var updates = new ClientUpdateState();
        var local = new LocalComponents(bench.Scopes, health, updates, NullLogger<LocalComponents>.Instance);
        using var runtime = new NativeXrayRuntime(core, store, local, NullLogger<NativeXrayRuntime>.Instance);
        var engine = new NativeXrayRouting(runtime);
        var id = Guid.NewGuid();
        var inbound = new XrayRouteInbound(id, Inbound, Inbound);
        var selector = XrayRouteBuilder.Selector(id);
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var query = new XrayRouteQuestion(Inbound, "192.0.2.17", true, 443, "tcp", "");
        managed.Stop();
        adjacent.Stop();
        var original = new[] { "192.0.2.14", "qa1176.test" };
        await ApplyAsync(original).ConfigureAwait(false);
        var before = await engine.TestAsync(state.PanelId, query, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Direct, before.Outbound);
        var expanded = new[] { "192.0.2.14", "qa1176.test", "192.0.2.17" };
        await ApplyAsync(expanded).ConfigureAwait(false);
        var after = await engine.TestAsync(state.PanelId, query, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Block, after.Outbound);

        const string reject = """
            CREATE TRIGGER reject_route BEFORE UPDATE ON XrayCore
            BEGIN SELECT RAISE(ABORT, 'reject route'); END;
            """;
        await bench.Db.Database.ExecuteSqlRawAsync(reject, ct).ConfigureAwait(false);
        var error = await Assert.ThrowsAsync<XrayFailure>(() => ApplyAsync(original)).ConfigureAwait(false);
        Assert.Equal("xray-settings", error.Code);
        var restored = await engine.TestAsync(state.PanelId, query, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Block, restored.Outbound);
        Assert.Equal(1, core.Starts);
        var queried = resolver.Pending();
        Assert.False(queried);

        async Task ApplyAsync(string[] addresses)
        {
            var current = await engine.ReadAsync(ct).ConfigureAwait(false);
            var rule = new RouteRule { Id = 7, Name = "Address", Action = RouteAction.Block, Targets = addresses };
            var direct = new RouteRule { Id = 8, Position = 1, Name = "Default", Action = RouteAction.Direct };
            var rules = new[] { rule, direct };
            var selectors = new[] { selector };
            var plan = RoutePlan.Build(rules, [], index, selectors);
            var inbounds = new[] { inbound };
            var change = XrayRouteBuilder.Build(current.Document, plan, inbounds, [], true, dns, true);
            await engine.ReplaceAsync(current, change, true, Inbound, ct).ConfigureAwait(false);
        }
    }

    private static HashSet<int> ProcessIds(string name)
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                ids.Add(process.Id);
            }
        }
        return ids;
    }

    private static TcpListener Listen()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int PortOf(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static NativeXrayState Initial(int inboundPort, int targetPort)
    {
        var state = new NativeXrayState { NextId = 2 };
        state.Template["routing"]!["domainStrategy"] = "AsIs";
        var target = $"{Loopback}:{targetPort}";
        var names = new[] { "localhost" };
        var ids = new[] { "01" };
        var input = new XrayInterfaceFields(Inbound, Loopback, inboundPort, "", "/", "auto", target,
            names, ids, null, Loopback, inboundPort, Transport: "tcp");
        var fields = XrayInterfaceBuilder.WithGeneratedKey(input);
        var inbound = new NativeXrayInbound(1, Inbound, fields, true);
        state.Inbounds.Add(inbound);
        return state;
    }

    private static XrayRouteChange Routes(
        XrayRouteTemplate current,
        XrayRouteInbound inbound,
        string strategy,
        string[] live)
    {
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var key = XrayRouteBuilder.Selector(inbound.Id);
        var first = new OutboundConfig { Name = "east", Mark = 0xa601, Probe = Loopback };
        var second = new OutboundConfig { Name = "west", Mark = 0xa602, Probe = Loopback };
        var order = strategy == BalanceStrategy.RoundRobin ? new[] { "west", "east" } : ["east", "west"];
        var weights = new Dictionary<string, int>();
        if (strategy == BalanceStrategy.Weighted)
        {
            weights["west"] = 3;
        }
        var group = new Balancer { Name = "group", Strategy = strategy, Members = order, Weights = weights };
        var states = new Dictionary<string, OutboundState>
        {
            ["east"] = OutboundState.Missing("east") with { Connections = 5 },
            ["west"] = OutboundState.Missing("west") with { Connections = 2 },
        };
        var delays = new Dictionary<string, double> { ["east"] = 20, ["west"] = 10 };
        var rule = new RouteRule { Id = 7, Name = "Test", Outbound = "group" };
        var available = live.ToHashSet(StringComparer.Ordinal);
        var blocked = new RouteRule { Id = 6, Name = "Port", Action = RouteAction.Block, SourcePorts = ["49152"] };
        var plan = RoutePlan.Build([blocked, rule], [first, second], index, [key],
            balancers: [group], alive: available, latencies: delays, paths: states);
        return XrayRouteBuilder.Build(current.Document, plan, [inbound], [], true, null, true);
    }

    private sealed class LoopbackCore : IXrayCoreProcess, IXrayRuleUpdater
    {
        private readonly NativeXrayCore _core;
        private readonly int _port;
        private readonly int _destination;

        /// <summary>
        /// ctor
        /// </summary>
        internal LoopbackCore(NativeXrayCore core, int port, int destination)
        {
            _core = core;
            _port = port;
            _destination = destination;
        }

        internal int Starts { get; private set; }
        public string State => _core.State;
        public bool Running => _core.Running;
        public int Port => _core.Port;
        public Task<string> VersionAsync(CancellationToken ct) => _core.VersionAsync(ct);
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) =>
            _core.TestAsync(question, ct);
        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) =>
            _core.UsageAsync(withAddresses, ct);
        public Task ReplaceRulesAsync(string document, CancellationToken ct) => _core.ReplaceRulesAsync(document, ct);
        public ValueTask DisposeAsync() => _core.DisposeAsync();

        public Task ValidateAsync(string config, CancellationToken ct)
        {
            var document = WithAdjacentInbound(config);
            return _core.ValidateAsync(document, ct);
        }

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Starts++;
            var document = config is null ? null : WithAdjacentInbound(config);
            return _core.RestartAsync(document, ct);
        }

        private string WithAdjacentInbound(string config)
        {
            var document = JsonNode.Parse(config)!;
            var settings = new JsonObject { ["address"] = Loopback, ["port"] = _destination, ["network"] = "tcp" };
            var listener = new JsonObject
            {
                ["tag"] = "adjacent",
                ["protocol"] = "dokodemo-door",
                ["listen"] = Loopback,
                ["port"] = _port,
                ["settings"] = settings
            };
            document["inbounds"]!.AsArray().Add(listener);
            return document.ToJsonString();
        }
    }
}
