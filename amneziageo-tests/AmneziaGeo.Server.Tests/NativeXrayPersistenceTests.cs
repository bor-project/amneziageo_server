using System.Text.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class NativeXrayPersistenceTests
{
    [Fact]
    public async Task RejectedWritesLeaveNeitherAnInterfaceNorAClientAndRetryIsSafe()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var panel = new Panel(bench, protection);
        var db = bench.Db;
        var create = await panel.PrepareAsync("create", ct).ConfigureAwait(false);
        const string rejectInterface = """
            CREATE TRIGGER reject_interface AFTER INSERT ON XrayInterfaces
            BEGIN SELECT RAISE(ABORT, 'reject interface'); END;
            """;
        await db.Database.ExecuteSqlRawAsync(rejectInterface, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => panel.Interfaces.ApplyAsync(create, ct)).ConfigureAwait(false);
        Assert.Empty(db.XrayInterfaces);
        var empty = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Empty(empty.Inbounds);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_interface", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var first = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var replay = await panel.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var unchanged = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Equal("recorded", replay.State);
        Assert.Same(first, unchanged);
        var conflicting = create with { Fields = create.Fields! with { Name = "Different" } };
        var conflict = await Assert.ThrowsAsync<XrayFailure>(() => panel.Interfaces.ApplyAsync(conflicting, ct)).ConfigureAwait(false);
        Assert.Equal("xray-identity-conflict", conflict.Code);
        var enable = await panel.PrepareAsync("switch", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(enable, ct).ConfigureAwait(false);
        var previous = panel.Core.Body;
        Assert.NotNull(previous);
        var client = Guid.NewGuid();
        var request = new XrayConfigurationRequest(client, "Client", null);
        const string rejectBinding = """
            CREATE TRIGGER reject_binding AFTER INSERT ON XrayConfigurations
            BEGIN SELECT RAISE(ABORT, 'reject binding'); END;
            """;
        await db.Database.ExecuteSqlRawAsync(rejectBinding, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => panel.Clients.CreateAsync(create.Id, request, ct)).ConfigureAwait(false);
        Assert.Empty(db.XrayClients);
        Assert.Empty(db.XrayConfigurations);
        var rolledBack = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Empty(rolledBack.Clients);
        var restoredBody = previous == panel.Core.Body;
        Assert.True(restoredBody);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_binding", ct).ConfigureAwait(false);
        await panel.Clients.CreateAsync(create.Id, request, ct).ConfigureAwait(false);
        await panel.Clients.CreateAsync(create.Id, request, ct).ConfigureAwait(false);
        var interfaces = db.XrayInterfaces.AsNoTracking();
        var entry = Assert.Single(interfaces);
        Assert.Null(entry.PendingOperation);
        var configurations = db.XrayConfigurations.AsNoTracking();
        var binding = Assert.Single(configurations);
        Assert.True(binding.Ready);
        var account = Assert.Single(db.XrayClients);
        Assert.Equal(account.Id, binding.ClientId);
        using var fresh = new Panel(bench, protection);
        var restored = await fresh.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var member = Assert.Single(restored.Clients);
        var inbound = Assert.Single(restored.Inbounds);
        var assigned = Assert.Single(member.InboundIds);
        Assert.Equal(create.PanelId, restored.PanelId);
        Assert.True(inbound.Enabled);
        Assert.Equal(inbound.Id, assigned);
        var repeated = await fresh.Clients.CreateAsync(create.Id, request, ct).ConfigureAwait(false);
        Assert.True(repeated);
    }

    [Fact]
    public async Task AFailedRemovalKeepsTheLastTrafficSampleWithoutDroppingTheBinding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var panel = new Panel(bench, protection);
        var create = await panel.PrepareAsync("create", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var enable = await panel.PrepareAsync("switch", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(enable, ct).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var request = new XrayConfigurationRequest(id, "Client", null);
        await panel.Clients.CreateAsync(create.Id, request, ct).ConfigureAwait(false);
        var before = panel.Core.Body;
        var saved = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(saved.Clients);
        var traffic = new Dictionary<string, long> { ["user>>>" + client.Email + ">>>traffic>>>uplink"] = 42 };
        panel.Core.Usage = new NativeXrayUsage(traffic, []);
        const string reject = """
            CREATE TRIGGER reject_delete AFTER DELETE ON XrayConfigurations
            BEGIN SELECT RAISE(ABORT, 'reject removal'); END;
            """;
        await bench.Db.Database.ExecuteSqlRawAsync(reject, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => panel.Clients.RemoveAsync(id, ct)).ConfigureAwait(false);
        var sameBody = before == panel.Core.Body;
        Assert.True(sameBody);
        var bindings = bench.Db.XrayConfigurations.AsNoTracking();
        var binding = Assert.Single(bindings);
        Assert.True(binding.Ready);
        using var afterFailure = new Panel(bench, protection);
        var reloaded = await afterFailure.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var member = Assert.Single(reloaded.Clients);
        Assert.Single(member.InboundIds);
        Assert.Equal(42, member.Upload);
        await bench.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_delete", ct).ConfigureAwait(false);
        await panel.Clients.RemoveAsync(id, ct).ConfigureAwait(false);
        await panel.Clients.RemoveAsync(id, ct).ConfigureAwait(false);
        Assert.Empty(bench.Db.XrayConfigurations);
        using var restarted = new Panel(bench, protection);
        var final = await restarted.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var detached = Assert.Single(final.Clients);
        Assert.Equal(42, detached.Upload);
        Assert.Empty(detached.InboundIds);
    }

    [Fact]
    public async Task CancellationBeforeApplyingLeavesNoDraftAndStoppingFlushesTraffic()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var panel = new Panel(bench, protection);
        var create = await panel.PrepareAsync("create", ct).ConfigureAwait(false);
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(ct);
        panel.Core.Validated = interrupted.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            panel.Interfaces.ApplyAsync(create, interrupted.Token)).ConfigureAwait(false);
        Assert.Empty(bench.Db.XrayInterfaces);
        panel.Core.Validated = null;
        await panel.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var enable = await panel.PrepareAsync("switch", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(enable, ct).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var request = new XrayConfigurationRequest(id, "Client", null);
        await panel.Clients.CreateAsync(create.Id, request, ct).ConfigureAwait(false);
        var current = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(current.Clients);
        await panel.Runtime.StartAsync(ct).ConfigureAwait(false);
        var limit = TimeSpan.FromSeconds(10);
        await panel.Core.Measured.Task.WaitAsync(limit, ct).ConfigureAwait(false);
        var traffic = new Dictionary<string, long> { ["user>>>" + client.Email + ">>>traffic>>>downlink"] = 1024 };
        panel.Core.Usage = new NativeXrayUsage(traffic, []);
        await panel.Runtime.StopAsync(ct).ConfigureAwait(false);
        Assert.False(panel.Core.Running);
        using var fresh = new Panel(bench, protection);
        var saved = await fresh.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var restored = Assert.Single(saved.Clients);
        Assert.Equal(1024, restored.Download);
    }

    [Fact]
    public async Task ProtocolChangesKeepTheKeyAndAccountAcrossRollbackAndRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var panel = new Panel(bench, protection);
        var create = await panel.PrepareAsync("create", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var enable = await panel.PrepareAsync("switch", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(enable, ct).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var client = new XrayConfigurationRequest(id, "Client", null);
        await panel.Clients.CreateAsync(create.Id, client, ct).ConfigureAwait(false);
        var before = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var old = Assert.Single(before.Inbounds);
        var account = Assert.Single(before.Clients);
        var list = await panel.Interfaces.ListAsync(true, ct).ConfigureAwait(false);
        var item = Assert.Single(list.Items);
        var fields = item.Fields! with
        {
            Protocol = "trojan", Transport = "tcp", PublishedHost = "alternate.example.org", PublishedPort = 7443
        };
        var input = new XrayInterfaceRequest(item.Id, "edit", item.PanelId, item.InboundId, fields, null, item.Revision, null);
        var preview = await panel.Interfaces.PreviewAsync(input, ct).ConfigureAwait(false);
        Assert.Contains("transport", preview.Changes);
        Assert.Contains("publication", preview.Changes);
        var edit = input with { Revision = preview.Revision };
        const string reject = """
            CREATE TRIGGER reject_protocol AFTER UPDATE ON XrayInboundSettings
            BEGIN SELECT RAISE(ABORT, 'reject protocol'); END;
            """;
        await bench.Db.Database.ExecuteSqlRawAsync(reject, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => panel.Interfaces.ApplyAsync(edit, ct)).ConfigureAwait(false);
        var bindings = bench.Db.XrayInterfaces.AsNoTracking();
        var previous = Assert.Single(bindings);
        Assert.Null(previous.PendingOperation);
        Assert.Equal(old.Fields.PublishedHost, previous.PublishedHost);
        var reverted = await panel.Runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Same(before, reverted);
        await bench.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_protocol", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(edit, ct).ConfigureAwait(false);
        using var fresh = new Panel(bench, protection);
        var loaded = await fresh.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var inbound = Assert.Single(loaded.Inbounds);
        var restored = Assert.Single(loaded.Clients);
        Assert.Equal("trojan", inbound.Fields.Protocol);
        Assert.Equal("tcp", inbound.Fields.Transport);
        Assert.Equal(fields.PublishedHost, inbound.Fields.PublishedHost);
        Assert.Equal(fields.PublishedPort, inbound.Fields.PublishedPort);
        var sameKey = old.Fields.PrivateKey == inbound.Fields.PrivateKey;
        var sameCredential = account.Credential == restored.Credential;
        Assert.True(sameKey);
        Assert.True(sameCredential);
        var view = await fresh.Clients.ReadClientAsync(id, ct).ConfigureAwait(false);
        Assert.Equal("active", view.Status);
        var profile = Assert.Single(view.Configurations);
        var link = Assert.Single(profile.Links);
        var valid = link.StartsWith("trojan://", StringComparison.Ordinal)
            && link.Contains("@alternate.example.org:7443", StringComparison.Ordinal);
        Assert.True(valid);
    }

    [Fact]
    public async Task AStaleWriterReloadsTheWinningRevisionBeforeRetrying()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var stale = new Panel(bench, protection);
        var initial = await stale.Runtime.ReadAsync(ct).ConfigureAwait(false);
        using var active = new Panel(bench, protection);
        var create = await active.PrepareAsync("create", ct).ConfigureAwait(false);
        Assert.Equal(initial.PanelId, create.PanelId);
        await active.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var conflict = await stale.Runtime.ChangeAsync(Toggle, ct).ConfigureAwait(false);
        Assert.Equal(XrayChangeState.Conflict, conflict.State);
        Assert.Equal("xray-revision", conflict.Code);
        var fresh = await stale.Runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Single(fresh.Inbounds);
        Assert.Equal(initial.RoutingEnabled, fresh.RoutingEnabled);
        var retry = await stale.Runtime.ChangeAsync(Toggle, ct).ConfigureAwait(false);
        Assert.Equal(XrayChangeState.Recorded, retry.State);
        using var restarted = new Panel(bench, protection);
        var committed = await restarted.Runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Single(committed.Inbounds);
        Assert.NotEqual(initial.RoutingEnabled, committed.RoutingEnabled);

        static XrayChange<string> Toggle(NativeXrayState state)
        {
            state.RoutingEnabled = !state.RoutingEnabled;
            return new XrayChange<string>(XrayChangeState.Recorded, state.PanelId);
        }
    }

    [Fact]
    public async Task ResumingAnUnreadyClientBindingPreservesTheExistingIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var panel = new Panel(bench, protection);
        var create = await panel.PrepareAsync("create", ct).ConfigureAwait(false);
        await panel.Interfaces.ApplyAsync(create, ct).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var scope = id.ToString("N");
        var protector = protection.CreateProtector("AmneziaGeo.Xray.ClientCredential.v1", scope);
        var credential = Guid.NewGuid();
        var text = credential.ToString("D");
        var account = new XrayClientEntity
        {
            Id = id, PanelId = create.PanelId, ProviderEmail = "ag-" + scope, Name = "Existing",
            Credential = protector.Protect(text)
        };
        var pending = new XrayConfigurationEntity { Id = id, ClientId = id, Client = account, InterfaceId = create.Id };
        bench.Db.XrayConfigurations.Add(pending);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        using var restarted = new Panel(bench, protection);
        var input = new XrayConfigurationRequest(id, account.Name, null);
        await restarted.Clients.CreateAsync(create.Id, input, ct).ConfigureAwait(false);
        var configurations = bench.Db.XrayConfigurations.AsNoTracking();
        var ready = Assert.Single(configurations);
        Assert.True(ready.Ready);
        Assert.Equal(id, ready.ClientId);
        using var final = new Panel(bench, protection);
        var saved = await final.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(saved.Clients);
        Assert.Single(client.InboundIds);
        var preserved = client.Credential == credential;
        Assert.True(preserved);
    }

    [Fact]
    public async Task APreviouslyQueuedInterfaceCanBeRecoveredWithoutRegeneratingItsKey()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        using var panel = new Panel(bench, protection);
        var request = await panel.PrepareAsync("create", ct).ConfigureAwait(false);
        var tag = "ag-" + request.Id.ToString("N");
        var fields = XrayInterfaceBuilder.WithGeneratedKey(request.Fields!);
        var operation = new XrayOperation(request.Id, "create", request.PanelId, null, tag, null, fields, null);
        var json = JsonSerializer.Serialize(operation);
        var protector = protection.CreateProtector("AmneziaGeo.Xray.InterfaceOperation.v1");
        var pending = protector.Protect(json);
        var binding = new XrayInterfaceEntity
        {
            Id = request.Id, PanelId = request.PanelId, Tag = tag, Name = fields.Name,
            Managed = true, CreatedHere = true, PendingOperation = pending
        };
        bench.Db.XrayInterfaces.Add(binding);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await panel.Interfaces.RetryAsync(request.Id, ct).ConfigureAwait(false);
        var rows = bench.Db.XrayInterfaces.AsNoTracking();
        var row = Assert.Single(rows);
        Assert.Null(row.PendingOperation);
        using var restarted = new Panel(bench, protection);
        var restored = await restarted.Runtime.ReadAsync(ct).ConfigureAwait(false);
        var inbound = Assert.Single(restored.Inbounds);
        Assert.Equal(row.InboundId, inbound.Id);
        var kept = inbound.Fields.PrivateKey == fields.PrivateKey;
        Assert.True(kept);
    }

    private sealed class Panel : IDisposable
    {
        internal Process Core { get; } = new();
        internal NativeXrayRuntime Runtime { get; }
        internal XrayInterfaceService Interfaces { get; }
        internal XrayConfigurationService Clients { get; }

        /// <summary>
        /// ctor
        /// </summary>
        internal Panel(Bench bench, IDataProtectionProvider protection)
        {
            var store = new NativeXrayStore(bench.Scopes, protection, NullLogger<NativeXrayStore>.Instance);
            var health = new PanelHealth(string.Empty, bench.DatabasePath);
            var updates = new ClientUpdateState();
            var local = new LocalComponents(bench.Scopes, health, updates, NullLogger<LocalComponents>.Instance);
            Runtime = new NativeXrayRuntime(Core, store, local, NullLogger<NativeXrayRuntime>.Instance);
            var inbounds = new NativeXrayInbounds(Runtime);
            var clients = new NativeXrayClients(Runtime);
            var gate = new XrayInterfaceGate();
            Interfaces = new XrayInterfaceService(bench.Db, inbounds, inbounds, gate, protection,
                NullLogger<XrayInterfaceService>.Instance);
            Clients = new XrayConfigurationService(bench.Db, inbounds, clients, clients, inbounds, clients,
                protection, bench.Clock, gate, NullLogger<XrayConfigurationService>.Instance);
        }

        internal async Task<XrayInterfaceRequest> PrepareAsync(string action, CancellationToken ct)
        {
            var inventory = await Interfaces.ListAsync(true, ct).ConfigureAwait(false);
            var existing = inventory.Items.SingleOrDefault();
            var fields = existing is null
                ? new XrayInterfaceFields("Test", "127.0.0.1", 8443, "", "/x", "auto", "example.org:443",
                    ["example.org"], ["0123"], null, "server.example.org", 443)
                : null;
            var id = existing?.Id ?? Guid.NewGuid();
            var request = new XrayInterfaceRequest(id, action, inventory.PanelId!, existing?.InboundId,
                fields, existing is not null, existing?.Revision, null);
            var preview = await Interfaces.PreviewAsync(request, ct).ConfigureAwait(false);
            return request with { Revision = preview.Revision };
        }

        public void Dispose() => Runtime.Dispose();
    }

    private sealed class Process : IXrayCoreProcess
    {
        internal string? Body { get; private set; }
        internal NativeXrayUsage Usage { get; set; } = NativeXrayUsage.Empty;
        internal TaskCompletionSource Measured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action? Validated { get; set; }
        public string State => Running ? "running" : "stopped";
        public bool Running => Body is not null;
        public int Port => 26711;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) => throw new NotSupportedException();

        public Task ValidateAsync(string config, CancellationToken ct)
        {
            Validated?.Invoke();
            return Task.CompletedTask;
        }

        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct)
        {
            var sample = Usage;
            Measured.TrySetResult();
            return Task.FromResult(sample);
        }

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Body = config;
            Usage = NativeXrayUsage.Empty;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Body = null;
            return ValueTask.CompletedTask;
        }
    }
}
