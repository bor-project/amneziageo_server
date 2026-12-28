using System.Globalization;
using System.Net;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

[Collection("Xray personal devices")]
public sealed class PersonalDelegatedBindingTests
{
    private const string Host = "vpn.example.test";
    private const string Link = "personal-test-link";

    [Fact]
    public async Task AwgUsesTheGrantedInterfaceAndNeverExportsTheMemberAsIndependent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: AddServices);
        var network = bench.Services.GetRequiredService<Ledger>();
        network.Links.Add("awg1");
        var endpoint = ConfigDefaults.Fresh("awg1") with { Host = Host };
        var created = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var configId = created.Record!.Id;
        var target = configId.ToString(CultureInfo.InvariantCulture);
        var row = await AssignAsync(bench, AccessProtocol.Awg, target, ct).ConfigureAwait(false);
        var awg = ActivatorUtilities.CreateInstance<PersonalAwgProvisioner>(bench.Services);
        var grant = Grant(row);
        await awg.EnsureAsync(grant, ct).ConfigureAwait(false);
        await awg.EnsureAsync(grant, ct).ConfigureAwait(false);
        var clients = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(clients);
        var binding = client.Id.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(binding, row.BindingId);
        Assert.Empty(client.SubscriptionId);
        var hidden = await bench.Clients.ListIndependentAsync(null, ct).ConfigureAwait(false);
        Assert.Empty(hidden);
        var ids = new[] { client.Id };
        var selected = await bench.Clients.ByIdsAsync(ids, ct).ConfigureAwait(false);
        Assert.Empty(selected);
        var restricted = await bench.Clients.ContainsPersonalAsync(ids, ct).ConfigureAwait(false);
        Assert.True(restricted);
        var app = await PlainWireGuardApiTests.CreateAsync(bench).ConfigureAwait(false);
        await using (app.ConfigureAwait(false))
        {
            var url = app.Urls.Single();
            var address = new Uri(url);
            using var api = new HttpClient { BaseAddress = address };
            var path = $"/api/clients/{client.Id}";
            var text = path + "/config";
            using var export = await api.GetAsync(text, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, export.StatusCode);
            using var delete = await api.DeleteAsync(path, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
            var configPath = $"/api/configs/{configId}";
            using var remove = await api.DeleteAsync(configPath, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, remove.StatusCode);
        }

        var source = ActivatorUtilities.CreateInstance<PersonalAwgFileSource>(bench.Services);
        var pending = await bench.Clients.HelloAccessAsync(client, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Denied, pending);
        await CheckFilesAsync(bench, row, source, ct).ConfigureAwait(false);
        var active = await bench.Clients.HelloAccessAsync(client, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Personal, active);
        var servers = bench.Services.GetRequiredService<FederationStore>();
        await servers.RecordExchangeAttemptAsync(row.PeerId, Link, bench.Clock.Now, "unauthorized", ct)
            .ConfigureAwait(false);
        var denied = await bench.Clients.HelloAccessAsync(client, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Denied, denied);
        await WithdrawAsync(bench, row, source, awg, ct).ConfigureAwait(false);
        var remaining = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        Assert.Empty(remaining);
    }

    [Fact]
    public async Task XrayRejectsLegacyAndLocalDeviceOperationsOnADelegatedAccount()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: AddServices);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var target = inbound.ToString("D");
        var row = await AssignAsync(bench, AccessProtocol.Xray, target, ct).ConfigureAwait(false);
        var xray = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        var grant = Grant(row);
        await xray.EnsureAsync(grant, ct).ConfigureAwait(false);
        await xray.EnsureAsync(grant, ct).ConfigureAwait(false);
        var account = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Null(account.PersonalDeviceId);
        Assert.Equal(row.DeviceId, account.DelegatedDeviceId);
        Assert.Empty(account.SubscriptionId);
        var clients = bench.Services.GetRequiredService<XrayConfigurationService>();
        var visible = await clients.ListClientsAsync(ct).ConfigureAwait(false);
        Assert.Empty(visible);
        var exported = await clients.ListAsync(inbound, ct).ConfigureAwait(false);
        Assert.Empty(exported);
        var choices = await clients.ImportCandidatesAsync(inbound, ct).ConfigureAwait(false);
        Assert.Empty(choices);
        var own = new XrayImportRequest(inbound, account.ProviderEmail);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.ImportAsync(own, ct)).ConfigureAwait(false);
        var attach = new XraySubscriptionRequest("Legacy_link");
        await Assert.ThrowsAsync<XrayFailure>(() => clients.SetSubscriptionAsync(account.Id, attach, true, ct))
            .ConfigureAwait(false);
        var binding = Guid.Parse(row.BindingId!);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.RemoveAsync(binding, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.RemovePersonalAsync(inbound, binding, row.DeviceId, ct))
            .ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.EnsurePersonalAsync(inbound, binding, row.DeviceId, "other", ct))
            .ConfigureAwait(false);
        var source = ActivatorUtilities.CreateInstance<PersonalXrayFileSource>(bench.Services);
        await CheckFilesAsync(bench, row, source, ct).ConfigureAwait(false);
        var servers = bench.Services.GetRequiredService<FederationStore>();
        var removed = await servers.RevokePeerAsync(row.PeerId, ct).ConfigureAwait(false);
        Assert.True(removed);
        await WithdrawAsync(bench, row, source, xray, ct).ConfigureAwait(false);
        Assert.Empty(bench.Db.XrayClients);
        Assert.Empty(bench.Db.XrayConfigurations);
    }

    private static async Task CheckFilesAsync(
        Bench bench,
        DelegatedProfileEntity row,
        IPersonalFileSource source,
        CancellationToken ct)
    {
        Assert.Empty(bench.Db.PersonalOwners);
        Assert.Empty(bench.Db.PersonalDevices);
        Assert.Empty(bench.Db.PersonalSubscriptions);
        Assert.Empty(bench.Db.PersonalProfiles);
        var pending = await source.ReadDelegatedAsync(row, Host, ct).ConfigureAwait(false);
        Assert.Null(pending);
        row.Provisioned = true;
        row.PendingAction = AssignmentAction.Keep;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var file = await source.ReadDelegatedAsync(row, Host, ct).ConfigureAwait(false);
        Assert.NotNull(file);
        var snapshot = await bench.Db.Set<DelegatedProfileEntity>().AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        snapshot.OriginId = Guid.NewGuid();
        var other = await source.ReadDelegatedAsync(snapshot, Host, ct).ConfigureAwait(false);
        Assert.Null(other);
        snapshot.OriginId = row.OriginId;
        snapshot.Generation++;
        var stale = await source.ReadDelegatedAsync(snapshot, Host, ct).ConfigureAwait(false);
        Assert.Null(stale);
        var local = new PersonalProfileEntity
        {
            Id = row.Id,
            DeviceId = row.DeviceId,
            ServerId = row.ServerId,
            InterfaceId = row.InterfaceId,
            Protocol = row.Protocol,
            BindingId = row.BindingId,
            Allowed = true,
            Provisioned = true,
            Generation = row.Generation,
        };
        var unrelated = await source.ReadAsync(local, Host, ct).ConfigureAwait(false);
        Assert.Null(unrelated);
    }

    private static async Task WithdrawAsync(
        Bench bench,
        DelegatedProfileEntity row,
        IPersonalFileSource source,
        IPersonalProvisioner provisioner,
        CancellationToken ct)
    {
        var refused = await source.ReadDelegatedAsync(row, Host, ct).ConfigureAwait(false);
        Assert.Null(refused);
        var grant = Grant(row);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => provisioner.EnsureAsync(grant, ct))
            .ConfigureAwait(false);
        row.Allowed = false;
        row.PendingAction = AssignmentAction.Revoke;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await provisioner.RevokeAsync(grant, ct).ConfigureAwait(false);
        await provisioner.RevokeAsync(grant, ct).ConfigureAwait(false);
    }

    private static void AddServices(IServiceCollection services)
    {
        PersonalAwgProvisionerTests.AddHost(services);
        PersonalXrayFixture.AddServices(services);
    }

    private static async Task<DelegatedProfileEntity> AssignAsync(
        Bench bench,
        AccessProtocol protocol,
        string target,
        CancellationToken ct)
    {
        var servers = bench.Services.GetRequiredService<FederationStore>();
        var local = await servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var peer = Guid.NewGuid();
        var roles = """[{"role":"amnezia","direction":"send"}]""";
        var key = new byte[] { 1 };
        var credentials = new FederationCredentials(Link, key);
        var added = await servers.AddPeerAsync(peer, "https://peer.example.net/", roles, bench.Clock.Now, ct, credentials)
            .ConfigureAwait(false);
        Assert.True(added);
        var grant = new InterfaceGrantEntity
        {
            Id = Guid.NewGuid(),
            PeerId = peer,
            LinkId = Link,
            Protocol = protocol,
            InterfaceId = target,
        };
        var row = new DelegatedProfileEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = Guid.NewGuid(),
            ServerId = local,
            OriginId = Guid.NewGuid(),
            GrantId = grant.Id,
            PeerId = peer,
            LinkId = Link,
            Protocol = protocol,
            InterfaceId = target,
            Generation = 1,
            BindingId = protocol == AccessProtocol.Xray ? Guid.NewGuid().ToString("D") : null,
            Allowed = true,
            PendingAction = AssignmentAction.Create,
        };
        bench.Db.Set<InterfaceGrantEntity>().Add(grant);
        bench.Db.Set<DelegatedProfileEntity>().Add(row);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row;
    }

    private static PersonalGrant Grant(DelegatedProfileEntity row) =>
        new(row.Id, row.DeviceId, row.ServerId, row.InterfaceId, row.BindingId, "peer", "member", null)
        {
            Delegated = true,
        };
}
