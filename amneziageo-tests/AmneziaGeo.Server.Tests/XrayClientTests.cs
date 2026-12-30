using System.Text.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayClientTests
{
    [Fact]
    public async Task MigrationPreservesTheExistingConfigurationAndProtectedCredential()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        using var historical = LegacyDatabase.Open(db);
        var migration = historical.GetService<IMigrator>();
        var id = Guid.NewGuid();
        var inbound = Guid.NewGuid();
        var row = new XrayInterfaceEntity { Id = inbound, PanelId = "test-panel", Tag = "test-inbound", Managed = true };

        await migration.MigrateAsync("20261227134000_XrayConfigurations", ct).ConfigureAwait(false);
        db.XrayInterfaces.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var values = new object[] { id, inbound, "Client name", "stable-subscription", "protected-credential", true };
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO XrayConfigurations (Id, InterfaceId, Name, SubscriptionId, Credential, Ready) VALUES ({0}, {1}, {2}, {3}, {4}, {5})",
            values,
            ct).ConfigureAwait(false);
        await migration.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);

        var upgraded = await db.XrayConfigurations.Include(one => one.Client).SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(id, upgraded.Id);
        Assert.Equal(id, upgraded.ClientId);
        Assert.Equal(inbound, upgraded.InterfaceId);
        Assert.True(upgraded.Ready);
        Assert.Equal("test-panel", upgraded.Client.PanelId);
        Assert.Equal("ag-" + id.ToString("N"), upgraded.Client.ProviderEmail);
        Assert.Equal("Client name", upgraded.Client.Name);
        Assert.Equal("stable-subscription", upgraded.Client.SubscriptionId);
        Assert.Equal("protected-credential", upgraded.Client.Credential);

        await migration.MigrateAsync("20261227134000_XrayConfigurations", ct).ConfigureAwait(false);
        await migration.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var restored = await db.XrayConfigurations.Include(one => one.Client).SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(id, restored.Id);
        Assert.Equal(upgraded.Client.Credential, restored.Client.Credential);
    }

    [Fact]
    public async Task ForeignConfigurationStaysPrivateUntilItsLocalBindingIsRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var scopes = bench.Services.GetRequiredService<IServiceScopeFactory>();
        var protection = new EphemeralDataProtectionProvider();
        var store = new NativeXrayStore(scopes, protection, NullLogger<NativeXrayStore>.Instance);
        var options = new ConfigurationManager();
        await using var core = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var health = new PanelHealth(string.Empty, bench.DatabasePath);
        var updates = new ClientUpdateState();
        var local = new LocalComponents(scopes, health, updates, NullLogger<LocalComponents>.Instance);
        using var runtime = new NativeXrayRuntime(core, store, local, NullLogger<NativeXrayRuntime>.Instance);
        var inbounds = new NativeXrayInbounds(runtime);
        var clients = new NativeXrayClients(runtime);
        var gate = new XrayInterfaceGate();
        var service = new XrayConfigurationService(bench.Db, inbounds, clients, clients, inbounds, clients,
            protection, bench.Clock, gate, NullLogger<XrayConfigurationService>.Instance);
        var inbound = new XrayInterfaceEntity
        {
            Id = Guid.NewGuid(), PanelId = "foreign", Name = "Legacy", Tag = "legacy", InboundId = 1, Managed = true
        };
        var account = new XrayClientEntity
        {
            Id = Guid.NewGuid(), PanelId = inbound.PanelId, Name = "Legacy client", ProviderEmail = "legacy",
            SubscriptionId = "Legacy_Subscription", Credential = "foreign-credential"
        };
        var row = new XrayConfigurationEntity
        {
            Id = Guid.NewGuid(), ClientId = account.Id, Client = account, InterfaceId = inbound.Id, Ready = true
        };
        bench.Db.XrayInterfaces.Add(inbound);
        bench.Db.XrayConfigurations.Add(row);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);

        var view = await service.ReadClientAsync(account.Id, ct).ConfigureAwait(false);
        Assert.Equal("xray-panel-changed", view.Problem);
        Assert.Empty(view.SubscriptionId);
        var configurations = await service.ListAsync(inbound.Id, ct).ConfigureAwait(false);
        var configuration = Assert.Single(configurations);
        Assert.Empty(configuration.Links);
        Assert.Empty(configuration.SubscriptionId);
        var published = await service.ReadXrayAsync(account.SubscriptionId, ct).ConfigureAwait(false);
        Assert.NotNull(published);
        Assert.True(published.Available);
        Assert.Empty(published.Members);
        Assert.Single(bench.Db.XrayConfigurations);

        await service.RemoveAsync(row.Id, ct).ConfigureAwait(false);
        await service.RemoveAsync(row.Id, ct).ConfigureAwait(false);
        Assert.Empty(bench.Db.XrayConfigurations);
        Assert.Single(bench.Db.XrayInterfaces);
        var preserved = Assert.Single(bench.Db.XrayClients);
        Assert.Equal("foreign-credential", preserved.Credential);
        Assert.Equal("Legacy_Subscription", preserved.SubscriptionId);
    }

    [Fact]
    public void SharedTrafficIsReadOnceForAnAccountWithTwoInbounds()
    {
        var stats = JsonSerializer.SerializeToElement(new
        {
            clientStats = new[] { new { email = "client", enable = true, up = 10, down = 30 } }
        });
        var first = Snapshot(1, stats);
        var second = Snapshot(2, stats);

        var traffic = XrayClientState.Traffic([first, second], "client");
        Assert.NotNull(traffic);
        Assert.Equal(10, traffic.Upload);
        Assert.Equal(30, traffic.Download);
        Assert.Equal("active", XrayClientState.Status(new XrayClientPolicy(true, 0, 41, 0, ""), traffic, 50));
        Assert.Equal("spent", XrayClientState.Status(new XrayClientPolicy(true, 0, 40, 0, ""), traffic, 50));
        Assert.Equal("expired", XrayClientState.Status(new XrayClientPolicy(true, 50, 0, 0, ""), traffic, 50));
        Assert.Equal("disabled", XrayClientState.Status(new XrayClientPolicy(false, 0, 0, 0, ""), traffic, 50));
    }

    [Fact]
    public void NativePolicyCoversAllBindingsAndSurvivesReattachment()
    {
        var state = new NativeXrayState();
        var fields = Snapshot(1, default).Fields;
        var first = new NativeXrayInbound(1, "first", fields, true);
        var alternate = fields with { Port = 8443 };
        var second = new NativeXrayInbound(2, "second", alternate, true);
        state.Inbounds.Add(first);
        state.Inbounds.Add(second);
        var id = Guid.NewGuid();
        var credential = Guid.NewGuid();
        var identity = new XrayClientIdentity(state.PanelId, "shared", credential);
        var request = new XrayClientCreate(id, 1, "first", credential, state.PanelId, identity.Email);
        var extra = request with { InboundId = 2, InboundTag = "second", AttachExisting = true };
        var creation = NativeXrayClients.Bind(state, request, attach: true);
        var attachment = NativeXrayClients.Bind(state, extra, attach: true);
        var retry = NativeXrayClients.Bind(state, extra, attach: true);
        Assert.Equal(XrayChangeState.Recorded, creation.State);
        Assert.Equal(XrayChangeState.Recorded, attachment.State);
        Assert.Equal(XrayChangeState.Recorded, retry.State);
        var account = Assert.Single(state.Clients);
        Assert.Equal([1, 2], account.InboundIds);

        var policy = new XrayClientPolicy(true, 0, 40, 1, "shared", 0);
        var targets = new Dictionary<int, string> { [1] = first.Tag };
        var incomplete = NativeXrayClients.SetPolicy(state, identity, policy, targets);
        Assert.Equal(XrayChangeState.Conflict, incomplete.State);
        Assert.Same(account, state.Clients[0]);
        targets.Add(2, second.Tag);
        var saved = NativeXrayClients.SetPolicy(state, identity, policy, targets);
        Assert.Equal(XrayChangeState.Recorded, saved.State);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var blocked = state.Clients[0] with { Upload = 9, Download = 30, BlockedUntil = now + 60_000 };
        state.Clients[0] = blocked;
        var allowed = NativeXrayClients.IsActive(blocked, now);
        Assert.False(allowed);
        var snapshot = NativeXrayInbounds.Snapshot(state, second);
        var member = XrayClientState.Member(snapshot, identity.Email);
        var current = XrayClientState.Policy(member);
        var traffic = XrayClientState.Traffic([snapshot], identity.Email);
        var status = XrayClientState.Status(current, traffic, now);
        Assert.Equal(policy, current);
        Assert.Equal("ip-limited", status);

        var relaxed = policy with { IpLimit = 0 };
        var changed = NativeXrayClients.SetPolicy(state, identity, relaxed, targets);
        Assert.Equal(XrayChangeState.Recorded, changed.State);
        var released = NativeXrayClients.IsActive(state.Clients[0], now);
        Assert.True(released);
        var exhausted = state.Clients[0] with { Upload = 10 };
        state.Clients[0] = exhausted;
        NativeXrayClients.Bind(state, request, attach: false);
        NativeXrayClients.Bind(state, extra, attach: false);
        NativeXrayClients.Bind(state, extra, attach: true);
        var restored = Assert.Single(state.Clients);
        var active = NativeXrayClients.IsActive(restored, now);
        Assert.False(active);
        Assert.Equal([2], restored.InboundIds);
        Assert.Equal(relaxed, restored.Policy);
    }

    [Fact]
    public void HostsSupplyOrderedVariantsAndOverrideTransportPublicationFields()
    {
        var row = Snapshot(1, default);
        var credential = Guid.NewGuid();
        var binding = new XrayInterfaceEntity { PublishedHost = "primary.example.test", PublishedPort = 443 };
        var options = new XrayHostOptions("same", "edge.example.test", "front.example.test", "/edge", "firefox", "h2", false, false);
        var earlier = new XrayHostGroup("a", [1], ["edge1.example.test:9443"], 443, false, false, 1, "Edge", options);
        var later = new XrayHostGroup("b", [1], ["[2001:db8::2]:8443"], 443, false, false, 2);
        var disabled = new XrayHostGroup("c", [1], ["disabled.example.test"], 444, true);
        var hidden = new XrayHostGroup("d", [1], ["hidden.example.test"], 444, false, true);

        var subscription = XrayPublication.Build(binding, row, [later, disabled, hidden, earlier], "fallback.example.test", "Client", credential, true);
        var urls = subscription.Select(link => new Uri(link)).ToArray();
        Assert.Equal(["primary.example.test", "edge1.example.test", "[2001:db8::2]"], urls.Select(uri => uri.Host));
        Assert.Equal(9443, urls[1].Port);
        Assert.Equal(8443, urls[2].Port);
        Assert.Contains("sni=edge.example.test", urls[1].Query);
        Assert.Contains("host=front.example.test", urls[1].Query);
        Assert.Contains("path=%2Fedge", urls[1].Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fp=firefox", urls[1].Query);
        Assert.Contains("alpn=h2", urls[1].Query);
        Assert.All(urls, uri => Assert.Equal(credential.ToString("D"), uri.UserInfo));

        var direct = XrayPublication.Build(binding, row, [later, disabled, hidden, earlier], "fallback.example.test", "Client", credential, false);
        Assert.Contains(direct, link => new Uri(link).Host == "hidden.example.test");
    }

    private static XrayInterfaceSnapshot Snapshot(int id, JsonElement stats)
    {
        var inbound = new XrayInbound(id, "tag", "test", "vless", "", 443, true, true);
        var fields = new XrayInterfaceFields("test", "", 443, "", "/", "auto", "example.test:443", ["example.test"], ["01"], null, "", null);
        var key = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(new byte[32]);
        var stream = JsonSerializer.SerializeToElement(new { realitySettings = new { privateKey = key } });
        return new XrayInterfaceSnapshot(inbound, "revision", fields, true, true, 0, 0, stats, default, stream, default);
    }
}
