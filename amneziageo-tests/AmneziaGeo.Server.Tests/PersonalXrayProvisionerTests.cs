using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

[CollectionDefinition("Xray personal devices", DisableParallelization = true)]
public sealed class PersonalXrayCollection
{
}

[Collection("Xray personal devices")]
public sealed partial class PersonalXrayProvisionerTests
{
    [Fact]
    public async Task NativeCoreAppliesTheMembershipAndRemainsAvailableAfterOneRevocation()
    {
        var executable = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(executable);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var timeout = TimeSpan.FromSeconds(60);
        limit.CancelAfter(timeout);
        var ct = limit.Token;
        var options = new ConfigurationManager { ["Xray:Executable"] = executable };
        var core = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        await using var release = core.ConfigureAwait(false);
        using var bench = new Bench(configure: services =>
        {
            services.AddSingleton<IXrayCoreProcess>(core);
            PersonalXrayFixture.AddServices(services);
        });
        using var address = new TcpListener(IPAddress.Loopback, 0);
        address.Start();
        var port = ((IPEndPoint)address.LocalEndpoint).Port;
        Assert.NotEqual(port, core.Port);
        address.Stop();
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, port, ct).ConfigureAwait(false);
        var server = Guid.NewGuid();
        var phone = AddDevice(bench);
        var laptop = AddDevice(bench, phone.OwnerId);
        var left = AddProfile(bench, phone, server, inbound);
        var right = AddProfile(bench, laptop, server, inbound);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var first = Grant(left);
        var second = Grant(right);
        var service = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        await service.EnsureAsync(first, ct).ConfigureAwait(false);
        await service.EnsureAsync(second, ct).ConfigureAwait(false);
        var before = await LoadAsync(bench, ct).ConfigureAwait(false);
        Assert.Equal(2, before.Clients.Count);
        Assert.True(core.Running);
        left.Allowed = false;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await service.RevokeAsync(first, ct).ConfigureAwait(false);
        var after = await LoadAsync(bench, ct).ConfigureAwait(false);
        var member = Assert.Single(after.Clients);
        var remaining = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(laptop.Id, remaining.PersonalDeviceId);
        Assert.Equal(remaining.ProviderEmail, member.Email);
        var active = bench.Services.GetRequiredService<NativeXrayClients>();
        var identity = new XrayClientIdentity(after.PanelId, member.Email, member.Credential);
        var access = await active.ReadAccessAsync(identity, null, ct).ConfigureAwait(false);
        Assert.True(access.Allowed);
        await core.UsageAsync(false, ct).ConfigureAwait(false);
        Assert.True(core.Running);
    }

    [Fact]
    public async Task TwoDevicesShareNeitherAccountsNorAccessWhenAnInboundIsRemoved()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var first = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var second = await PersonalXrayFixture.AddInboundAsync(bench, 8444, ct).ConfigureAwait(false);
        var server = Guid.NewGuid();
        var phone = AddDevice(bench);
        var laptop = AddDevice(bench, phone.OwnerId);
        var main = AddProfile(bench, phone, server, first);
        var backup = AddProfile(bench, phone, server, second);
        var adjacent = AddProfile(bench, laptop, server, first);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        var mainGrant = Grant(main);
        var backupGrant = Grant(backup);
        var otherGrant = Grant(adjacent);
        await service.EnsureAsync(mainGrant, ct).ConfigureAwait(false);
        await service.EnsureAsync(backupGrant, ct).ConfigureAwait(false);
        await service.EnsureAsync(otherGrant, ct).ConfigureAwait(false);
        await service.EnsureAsync(mainGrant, ct).ConfigureAwait(false);
        var accounts = await bench.Db.XrayClients.AsNoTracking().ToDictionaryAsync(
            row => row.PersonalDeviceId!.Value, ct).ConfigureAwait(false);
        Assert.Equal(2, accounts.Count);
        Assert.All(accounts.Values, row => Assert.Empty(row.SubscriptionId));
        var stored = await bench.Db.XrayConfigurations.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        Assert.Equal(3, stored.Count);
        Assert.All(stored, row => Assert.True(row.Ready));
        var initial = await LoadAsync(bench, ct).ConfigureAwait(false);
        var original = initial.Clients.Single(row => row.Email == accounts[phone.Id].ProviderEmail);
        var other = initial.Clients.Single(row => row.Email == accounts[laptop.Id].ProviderEmail);
        Assert.Equal(2, original.InboundIds.Count);
        Assert.Single(other.InboundIds);
        var distinct = original.Credential != other.Credential;
        Assert.True(distinct);

        main.Allowed = false;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await service.RevokeAsync(mainGrant, ct).ConfigureAwait(false);
        await service.RevokeAsync(mainGrant, ct).ConfigureAwait(false);
        var partial = await LoadAsync(bench, ct).ConfigureAwait(false);
        var retained = partial.Clients.Single(row => row.Email == original.Email);
        var retainedId = Assert.Single(retained.InboundIds);
        var secondInbound = await bench.Db.XrayInterfaces.AsNoTracking()
            .SingleAsync(row => row.Id == second, ct).ConfigureAwait(false);
        Assert.Equal(secondInbound.InboundId, retainedId);
        var same = retained.Credential == original.Credential;
        Assert.True(same);

        backup.Retiring = true;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await service.RevokeAsync(backupGrant, ct).ConfigureAwait(false);
        var after = await LoadAsync(bench, ct).ConfigureAwait(false);
        var remaining = Assert.Single(after.Clients);
        var unchanged = remaining.Credential == other.Credential;
        Assert.True(unchanged);
        var survivor = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(accounts[laptop.Id].Id, survivor.Id);

        main.Allowed = true;
        main.BindingId = Guid.NewGuid().ToString("D");
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var restored = Grant(main);
        await service.EnsureAsync(restored, ct).ConfigureAwait(false);
        var reopened = await LoadAsync(bench, ct).ConfigureAwait(false);
        Assert.Equal(2, reopened.Clients.Count);
        var credentialsRotated = reopened.Clients.All(row =>
            row.Credential != original.Credential && row.Email != original.Email);
        Assert.True(credentialsRotated);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => service.RevokeAsync(mainGrant, ct))
            .ConfigureAwait(false);
    }

    [Fact]
    public async Task LegacyWritesAndForeignBindingsCannotClaimAPersonalAccount()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var owner = AddDevice(bench);
        var server = Guid.NewGuid();
        var profile = AddProfile(bench, owner, server, inbound);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var grant = Grant(profile);
        var provisioner = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        await provisioner.EnsureAsync(grant, ct).ConfigureAwait(false);
        var client = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var clients = bench.Services.GetRequiredService<XrayConfigurationService>();
        var absent = await clients.ReadXrayAsync(string.Empty, ct).ConfigureAwait(false);
        Assert.Null(absent);
        var offers = await clients.ListAsync(inbound, ct).ConfigureAwait(false);
        Assert.Empty(offers);
        var available = await clients.ImportCandidatesAsync(inbound, ct).ConfigureAwait(false);
        Assert.Empty(available);
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var members = await federation.ReadXrayChoicesAsync("amnezia", ct).ConfigureAwait(false);
        var subscriptions = await federation.ReadXrayChoicesAsync("subscriptions", ct).ConfigureAwait(false);
        Assert.Empty(members);
        Assert.Empty(subscriptions);
        var legacy = new XraySubscriptionRequest("Legacy_link");
        var id = Guid.Parse(grant.BindingId!);
        var attach = new XrayConfigurationRequest(id, client.Name, null, client.Id);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.CreateAsync(inbound, attach, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.SetSubscriptionAsync(id, legacy, false, ct))
            .ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.RemoveAsync(id, ct)).ConfigureAwait(false);
        var other = AddDevice(bench);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.EnsurePersonalAsync(inbound, id, other.Id, "other", ct))
            .ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.RemovePersonalAsync(inbound, id, other.Id, ct))
            .ConfigureAwait(false);
        var export = new XrayImportRequest(inbound, client.ProviderEmail);
        await Assert.ThrowsAsync<XrayFailure>(() => clients.ImportAsync(export, ct)).ConfigureAwait(false);
        var interfaces = bench.Services.GetRequiredService<XrayInterfaceService>();
        var list = await interfaces.ListAsync(true, ct).ConfigureAwait(false);
        var item = Assert.Single(list.Items);
        var delete = new XrayInterfaceRequest(inbound, "delete", item.PanelId, item.InboundId, null, null, item.Revision, null);
        var failure = await Assert.ThrowsAsync<XrayFailure>(() => interfaces.ApplyAsync(delete, ct)).ConfigureAwait(false);
        Assert.Equal("xray-in-use", failure.Code);
        var final = await LoadAsync(bench, ct).ConfigureAwait(false);
        var member = Assert.Single(final.Clients);
        Assert.Equal(client.ProviderEmail, member.Email);
        Assert.Single(member.InboundIds);
    }

    [Fact]
    public async Task ForeignPanelCannotProvisionOrRevokePersonalBindings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: services =>
        {
            PersonalXrayFixture.AddServices(services);
            services.AddSingleton<IXrayInterfaceReader, ExternalReader>();
        });
        var clients = bench.Services.GetRequiredService<XrayConfigurationService>();
        var inbound = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var device = Guid.NewGuid();
        var create = await Assert.ThrowsAsync<XrayFailure>(() =>
            clients.EnsurePersonalAsync(inbound, binding, device, "test", ct)).ConfigureAwait(false);
        Assert.Equal("xray-read-only", create.Code);
        var revoke = await Assert.ThrowsAsync<XrayFailure>(() =>
            clients.RemovePersonalAsync(inbound, binding, device, ct)).ConfigureAwait(false);
        Assert.Equal("xray-read-only", revoke.Code);
        Assert.Empty(bench.Db.XrayClients);
        Assert.Empty(bench.Db.XrayConfigurations);
    }

    [Fact]
    public async Task FailedRevocationPreservesTheMemberUntilTheRetryCommits()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var device = AddDevice(bench);
        var server = Guid.NewGuid();
        var profile = AddProfile(bench, device, server, inbound);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var grant = Grant(profile);
        var service = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        await service.EnsureAsync(grant, ct).ConfigureAwait(false);
        profile.Allowed = false;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        const string fail = """
            CREATE TRIGGER reject_revoke BEFORE DELETE ON XrayClients
            BEGIN SELECT RAISE(ABORT, 'reject revoke'); END;
            """;
        await bench.Db.Database.ExecuteSqlRawAsync(fail, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<XrayFailure>(() => service.RevokeAsync(grant, ct)).ConfigureAwait(false);
        var runtime = bench.Services.GetRequiredService<NativeXrayRuntime>();
        var active = await runtime.ReadAsync(ct).ConfigureAwait(false);
        var stored = await LoadAsync(bench, ct).ConfigureAwait(false);
        Assert.Single(active.Clients);
        Assert.Single(stored.Clients);
        await bench.Db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_revoke", ct).ConfigureAwait(false);
        await service.RevokeAsync(grant, ct).ConfigureAwait(false);
        var empty = await LoadAsync(bench, ct).ConfigureAwait(false);
        Assert.Empty(empty.Clients);
        var current = await runtime.ReadAsync(ct).ConfigureAwait(false);
        Assert.Empty(current.Clients);
    }

    private static PersonalDeviceEntity AddDevice(Bench bench, Guid? ownerId = null)
    {
        var owner = ownerId ?? Guid.NewGuid();
        if (ownerId is null)
        {
            var account = new PersonalOwnerEntity { Id = owner, Name = "home", Revision = 1 };
            bench.Db.PersonalOwners.Add(account);
        }

        var device = new PersonalDeviceEntity
        {
            Id = Guid.NewGuid(),
            OwnerId = owner,
            Name = "test",
            HardwareHash = Guid.NewGuid().ToString("N"),
            Allowed = true,
        };
        bench.Db.PersonalDevices.Add(device);
        return device;
    }

    private static PersonalProfileEntity AddProfile(
        Bench bench,
        PersonalDeviceEntity device,
        Guid server,
        Guid inbound)
    {
        var profile = new PersonalProfileEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            ServerId = server,
            InterfaceId = inbound.ToString("D"),
            Protocol = AccessProtocol.Xray,
            Generation = 1,
            BindingId = Guid.NewGuid().ToString("D"),
            Allowed = true,
            PendingAction = AssignmentAction.Create,
        };
        bench.Db.PersonalProfiles.Add(profile);
        return profile;
    }

    private static PersonalGrant Grant(PersonalProfileEntity profile) =>
        new(profile.Id, profile.DeviceId, profile.ServerId, profile.InterfaceId, profile.BindingId, "home", "test", null);

    private static Task<NativeXrayState> LoadAsync(Bench bench, CancellationToken ct)
    {
        var store = bench.Services.GetRequiredService<NativeXrayStore>();
        return store.LoadAsync(ct);
    }

    private sealed class ExternalReader : IXrayInterfaceReader
    {
        public Task<XrayInterfaceInventory> ReadInterfacesAsync(bool management, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<XrayDependencies> ReadDependenciesAsync(
            XrayInterfaceInventory inventory,
            XrayInterfaceSnapshot inbound,
            CancellationToken ct) => throw new NotSupportedException();
    }
}
