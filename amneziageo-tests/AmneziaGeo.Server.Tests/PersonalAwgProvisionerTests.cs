using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Access;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Names;
using AmneziaGeo.Server.Routing.Traffic;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalAwgProvisionerTests
{
    internal static void AddHost(IServiceCollection services)
    {
        var options = new InterfaceFileOptions { KeepFile = false };
        services.AddSingleton(options);
        services.AddSingleton<InterfaceFile>();
        services.AddSingleton<Ledger>();
        services.AddSingleton<Kernel>();
        services.AddSingleton<IHostNetwork>(provider => provider.GetRequiredService<Ledger>());
        services.AddSingleton<IAwgDevices>(provider => provider.GetRequiredService<Kernel>());
        services.AddSingleton<ClientHost>();
        services.AddSingleton<EndpointHost>();
        services.AddSingleton<EndpointKeeper>();
        services.AddSingleton<OutboundHost>();
        services.AddSingleton<RoutePlans>();
        services.AddSingleton<BalanceLive>();
        services.AddSingleton<DnsSets>();
        services.AddSingleton<StandInBook>();
        services.AddSingleton<AccessGate>();
        services.AddSingleton<NameGate>();
        services.AddScoped<RouteApplier>();
    }

    [Fact]
    public async Task HostFailureKeepsOneAssignmentAndRetryRemovesOnlyTheDisabledPeer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: AddHost);
        var grant = await PrepareAsync(bench, ct).ConfigureAwait(false);
        var network = bench.Services.GetRequiredService<Ledger>();
        var kernel = bench.Services.GetRequiredService<Kernel>();
        var awg = ActivatorUtilities.CreateInstance<PersonalAwgProvisioner>(bench.Services);
        await Assert.ThrowsAsync<InvalidOperationException>(() => awg.EnsureAsync(grant, ct)).ConfigureAwait(false);
        var members = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var first = Assert.Single(members);
        var profile = await bench.Db.PersonalProfiles.SingleAsync(ct).ConfigureAwait(false);
        var binding = first.Id.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(binding, profile.BindingId);
        Assert.False(profile.Provisioned);
        Assert.Empty(first.SubscriptionId);
        Assert.Equal(grant.TemplateId, first.TemplateId);
        var empty = await bench.Clients.SubscribedAsync(string.Empty, ct).ConfigureAwait(false);
        Assert.Empty(empty);
        var known = await bench.Clients.SubscriptionHasKeyAsync(string.Empty, first.PublicKey, ct).ConfigureAwait(false);
        Assert.False(known);

        network.Links.Add("awg1");
        network.Refuses = "firewall";
        await Assert.ThrowsAsync<InvalidOperationException>(() => awg.EnsureAsync(grant, ct)).ConfigureAwait(false);
        network.Refuses = string.Empty;
        var retry = grant with { BindingId = binding };
        using (var scope = bench.Scopes.CreateScope())
        {
            var reopened = ActivatorUtilities.CreateInstance<PersonalAwgProvisioner>(scope.ServiceProvider);
            await reopened.EnsureAsync(retry, ct).ConfigureAwait(false);
        }
        var restored = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var existing = Assert.Single(restored);
        Assert.Equal(first.Id, existing.Id);
        Assert.Equal(first.PublicKey, existing.PublicKey);
        Assert.Equal(first.Address, existing.Address);
        Assert.Contains(kernel.Updates[^1].Peers, p => p.PublicKey == first.PublicKey && !p.Remove);
        var extra = ClientDefaults.Fresh(first.ConfigId, "existing");
        var added = await bench.Clients.AddAsync(extra, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var legacy = added.Record!;
        var wrong = retry with { BindingId = legacy.Id.ToString(CultureInfo.InvariantCulture) };
        profile.Allowed = false;
        profile.PendingAction = AssignmentAction.Revoke;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => awg.RevokeAsync(wrong, ct)).ConfigureAwait(false);

        network.Links.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => awg.RevokeAsync(retry, ct)).ConfigureAwait(false);
        var held = await bench.Clients.FindAsync(first.Id, ct).ConfigureAwait(false);
        Assert.NotNull(held);
        Assert.False(held.IsEnabled);
        network.Links.Add("awg1");
        await awg.RevokeAsync(retry, ct).ConfigureAwait(false);
        await awg.RevokeAsync(retry, ct).ConfigureAwait(false);
        var remaining = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var survivor = Assert.Single(remaining);
        Assert.Equal(legacy.PublicKey, survivor.PublicKey);
        Assert.Equal(legacy.SubscriptionId, survivor.SubscriptionId);
        Assert.Contains(kernel.Updates[^2].Peers, p => p.PublicKey == first.PublicKey && p.Remove);
        Assert.Contains(kernel.Updates[^1].Peers, p => p.PublicKey == legacy.PublicKey && !p.Remove);
    }

    [Fact]
    public async Task LegacyWritesCannotChangePersonalAccessOrRemoveItsInterface()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: AddHost);
        var grant = await PrepareAsync(bench, ct).ConfigureAwait(false);
        var network = bench.Services.GetRequiredService<Ledger>();
        network.Links.Add("awg1");
        var awg = ActivatorUtilities.CreateInstance<PersonalAwgProvisioner>(bench.Services);
        await awg.EnsureAsync(grant, ct).ConfigureAwait(false);
        var members = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var first = Assert.Single(members);
        var extra = ClientDefaults.Fresh(first.ConfigId, "legacy");
        var added = await bench.Clients.AddAsync(extra, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var legacy = added.Record!;
        var remote = new PersonalProfileEntity
        {
            ServerId = Guid.NewGuid(),
            DeviceId = grant.DeviceId,
            Protocol = AccessProtocol.Awg,
            InterfaceId = grant.InterfaceId,
            BindingId = legacy.Id.ToString(CultureInfo.InvariantCulture),
            Generation = 1,
            Allowed = true,
            Provisioned = true,
        };
        bench.Db.PersonalProfiles.Add(remote);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var app = await PlainWireGuardApiTests.CreateAsync(bench).ConfigureAwait(false);
        await using (app.ConfigureAwait(false))
        {
            var url = app.Urls.Single();
            var baseAddress = new Uri(url);
            using var api = new HttpClient { BaseAddress = baseAddress };
            var changes = new ClientRequest { SubscriptionId = legacy.SubscriptionId };
            var clientUrl = $"/api/clients/{first.Id}";
            var list = await api.GetFromJsonAsync<ClientResponse[]>("/api/clients/", ct).ConfigureAwait(false);
            Assert.NotNull(list);
            var visible = Assert.Single(list);
            Assert.Equal(legacy.Id, visible.Id);
            using var direct = await api.GetAsync(clientUrl, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, direct.StatusCode);
            var textUrl = clientUrl + "/config";
            using var export = await api.GetAsync(textUrl, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, export.StatusCode);
            var resetUrl = clientUrl + "/limits/reset";
            using var reset = await api.PostAsync(resetUrl, null, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, reset.StatusCode);
            using var update = await api.PutAsJsonAsync(clientUrl, changes, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
            var switchUrl = $"{clientUrl}/switch";
            var off = new ClientSwitchRequest(false);
            using var disable = await api.PostAsJsonAsync(switchUrl, off, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, disable.StatusCode);
            using var removal = await api.DeleteAsync(clientUrl, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, removal.StatusCode);
            var mixedIds = new[] { legacy.Id, first.Id };
            var mixed = new ClientBatchRequest(mixedIds, false);
            using var batch = await api.PostAsJsonAsync("/api/clients/switch", mixed, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, batch.StatusCode);
            using var delete = await api.PostAsJsonAsync("/api/clients/remove", mixed, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
            var configUrl = $"/api/configs/{first.ConfigId}";
            using var endpoint = await api.DeleteAsync(configUrl, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, endpoint.StatusCode);
            var legacyUrl = $"/api/clients/{legacy.Id}";
            var rename = new ClientRequest { Name = "renamed" };
            using var edit = await api.PutAsJsonAsync(legacyUrl, rename, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        }

        var source = new ClientTemplate { Name = "copy" };
        var assignedIds = new[] { first.Id };
        var reassigned = await bench.Templates.AddAsync(source, assignedIds, ct).ConfigureAwait(false);
        Assert.Equal("personal-client", reassigned.Code);
        var templateId = first.TemplateId!.Value;
        var template = await bench.Templates.FindAsync(templateId, ct).ConfigureAwait(false);
        Assert.NotNull(template);
        var visibleMembers = await bench.Templates.MembersAsync(ct).ConfigureAwait(false);
        Assert.DoesNotContain(templateId, visibleMembers.Keys);
        var preserved = await bench.Templates.ChangeAsync(templateId, template, [], ct).ConfigureAwait(false);
        Assert.True(preserved.IsOk, preserved.Message);
        var after = await bench.Clients.FindAsync(first.Id, ct).ConfigureAwait(false);
        Assert.NotNull(after);
        Assert.True(after.IsEnabled);
        Assert.Equal(first.PublicKey, after.PublicKey);
        Assert.Equal(first.TemplateId, after.TemplateId);
        Assert.Empty(after.SubscriptionId);
        var neighbor = await bench.Clients.FindAsync(legacy.Id, ct).ConfigureAwait(false);
        Assert.NotNull(neighbor);
        Assert.True(neighbor.IsEnabled);
        Assert.Equal("renamed", neighbor.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyFederationSkipsPersonalBindingsButStillExportsStandaloneClients(bool publicOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: AddHost);
        var grant = await PrepareAsync(bench, ct).ConfigureAwait(false);
        var network = bench.Services.GetRequiredService<Ledger>();
        network.Links.Add("awg1");
        var awg = ActivatorUtilities.CreateInstance<PersonalAwgProvisioner>(bench.Services);
        await awg.EnsureAsync(grant, ct).ConfigureAwait(false);
        var members = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var personal = Assert.Single(members);
        var draft = ClientDefaults.Fresh(personal.ConfigId, "standalone") with { SubscriptionId = string.Empty };
        var result = await bench.Clients.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(result.IsOk, result.Message);
        var legacy = result.Record!;

        var store = bench.Services.GetRequiredService<FederationStore>();
        var peer = Guid.NewGuid();
        const string role = "amnezia";
        const string roles = """[{"role":"amnezia","profiles":true,"direction":"send"}]""";
        const string link = "test-link";
        var credentials = new FederationCredentials(link, [1]);
        var added = await store.AddPeerAsync(peer, "https://peer.example.net/", roles, bench.Clock.Now, ct, credentials)
            .ConfigureAwait(false);
        Assert.True(added);
        var initial = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(initial);
        var policy = initial.Policy with { Roles = [.. initial.Policy.Roles.Select(row => row with { Own = true })] };
        var saved = await store.SetPeerPolicyAsync(peer, link, policy, ct).ConfigureAwait(false);
        Assert.True(saved);
        var state = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(state);

        var http = new DefaultHttpContext { RequestServices = bench.Services };
        http.Request.Scheme = "https";
        var available = new Available();
        var view = publicOnly ? "public" : "full";
        var response = await FederationReplicaAdmin.ReadAsync(peer, role, view, http, store, available, bench.Db, ct)
            .ConfigureAwait(false);
        var value = Assert.IsAssignableFrom<IValueHttpResult>(response);
        var form = Assert.IsType<FederationReplicaGrantAnswer>(value.Value);
        var choice = Assert.Single(form.Choices);
        Assert.Equal(legacy.Id, choice.ClientId);
        var selected = new[] { personal.Id };
        var operations = new FederationOperations();
        var request = new FederationReplicaGrantRequest(selected, [], form.LinkVersion);
        var denied = await FederationReplicaAdmin.SaveAsync(
            peer, role, view, request, http, store, bench.Clients, bench.Configs, bench.Db, available, operations, ct)
            .ConfigureAwait(false);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(denied);
        Assert.Equal(400, status.StatusCode);
        var refused = await store.SetReplicaSelectionsAsync(peer, link, selected, [], [], [], ct, role, publicOnly)
            .ConfigureAwait(false);
        Assert.Null(refused);
        var standalone = new[] { legacy.Id };
        var permitted = await store.SetReplicaSelectionsAsync(peer, link, standalone, [], [], [], ct, role, publicOnly)
            .ConfigureAwait(false);
        Assert.NotNull(permitted);
        var feed = bench.Services.GetRequiredService<SubscriptionFeed>();
        var ledger = bench.Services.GetRequiredService<TrafficLedger>();
        var subscriptions = new SubscriptionState();
        var exporter = new FederationReplicaFeeds(store, bench.Clients, bench.Configs, subscriptions, feed, ledger);
        var documents = await exporter.BuildAsync(state, FederationReplicaSync.XrayVersion, ct).ConfigureAwait(false);
        var exported = Assert.Single(documents);
        Assert.Equal(publicOnly, exported.IsPublic);

        var device = new PersonalDeviceEntity
        {
            OwnerId = await bench.Db.PersonalOwners.Select(o => o.Id).SingleAsync(ct).ConfigureAwait(false),
            Name = "second",
            HardwareHash = "second-device",
            Allowed = true,
        };
        bench.Db.PersonalDevices.Add(device);
        var adopted = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            ServerId = grant.ServerId,
            Protocol = AccessProtocol.Awg,
            InterfaceId = grant.InterfaceId,
            BindingId = legacy.Id.ToString(CultureInfo.InvariantCulture),
            Generation = 1,
            Allowed = true,
            Provisioned = true,
        };
        bench.Db.PersonalProfiles.Add(adopted);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var stale = await exporter.BuildAsync(state, FederationReplicaSync.XrayVersion, ct).ConfigureAwait(false);
        Assert.Empty(stale);
    }

    private sealed class Available : IFederationAvailability
    {
        public Task<string[]> ReadAsync(CancellationToken ct) => Task.FromResult<string[]>(["amnezia"]);
    }

    private static async Task<PersonalGrant> PrepareAsync(Bench bench, CancellationToken ct)
    {
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var server = await federation.GetIdentityAsync(ct).ConfigureAwait(false);
        var endpoint = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
        var added = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var target = added.Record!.Id.ToString(CultureInfo.InvariantCulture);
        var template = new ClientTemplate { Name = "home" };
        var created = await bench.Templates.AddAsync(template, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var owner = new PersonalOwnerEntity { Name = "Тест", TemplateId = created.Record!.Id };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity
        {
            OwnerId = owner.Id,
            HardwareHash = "device-hash",
            Name = "Рабочий ноутбук",
            Allowed = true,
        };
        bench.Db.PersonalDevices.Add(device);
        var profile = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            Protocol = AccessProtocol.Awg,
            InterfaceId = target,
            ServerId = server,
            Generation = 1,
            Allowed = true,
            PendingAction = AssignmentAction.Create,
        };
        bench.Db.PersonalProfiles.Add(profile);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new PersonalGrant(profile.Id, device.Id, server, target, null, owner.Name, device.Name, owner.TemplateId);
    }
}
