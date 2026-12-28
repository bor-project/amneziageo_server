using System.Globalization;
using System.Security.Cryptography;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task RepeatedEnrollmentUsesOneDeviceAndConcurrentApprovalsRespectLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var key = NewKey();
        var other = NewKey();
        var token = owner.Token;
        var bad = NewKey();
        var unknown = await RequestAsync(bench, bad, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, unknown.Status);
        var malformed = await RequestAsync(bench, token, "phone,tablet", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, malformed.Status);
        var invalid = await RequestAsync(bench, token, "phone", token, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, invalid.Status);
        var requests = Enumerable.Range(0, 5).Select(_ => Task.Run(
            () => RequestAsync(bench, token, " phone ", key, ct), ct)).ToArray();
        var replies = await Task.WhenAll(requests).ConfigureAwait(false);
        var unique = replies.Distinct();
        var phone = Assert.Single(unique);
        Assert.Equal(AdmissionStatus.Pending, phone.Status);
        Assert.Equal(owner.Id, phone.OwnerId);
        var count = await bench.Db.PersonalDevices.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(1, count);
        var spoofed = await RequestAsync(bench, token, "phone", other, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, spoofed.Status);
        Assert.Null(spoofed.DeviceId);
        var changed = await RequestAsync(bench, token, "laptop", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, changed.Status);
        var laptop = await RequestAsync(bench, token, "laptop", other, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Pending, laptop.Status);
        var any = await bench.Db.PersonalProfiles.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(any);

        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var first = phone.DeviceId!.Value;
        var second = laptop.DeviceId!.Value;
        var stranger = await CreateAsync(bench, 0, ct).ConfigureAwait(false);
        var rejected = await manager.SetDeviceAsync(stranger.Id, first, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.NotFound, rejected.Outcome);
        var shared = await RequestAsync(bench, stranger.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Pending, shared.Status);
        Assert.NotEqual(first, shared.DeviceId);

        var approveFirst = Task.Run(() => manager.SetDeviceAsync(owner.Id, first, true, ct), ct);
        var approveSecond = Task.Run(() => manager.SetDeviceAsync(owner.Id, second, true, ct), ct);
        var results = await Task.WhenAll(approveFirst, approveSecond).ConfigureAwait(false);
        Assert.Single(results, item => item.Outcome == AccessOutcome.Accepted);
        Assert.Single(results, item => item.Outcome == AccessOutcome.LimitReached);
        var devices = await bench.Db.PersonalDevices.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var approved = Assert.Single(devices, item => item.Allowed);
        Assert.Equal(64, approved.HardwareHash.Length);
        Assert.Equal(64, approved.InstallationHash!.Length);
        Assert.NotEqual(key, approved.InstallationHash);
        Assert.NotEqual(other, approved.InstallationHash);
        Assert.NotNull(approved.LastSeenUtc);
        var repeated = await manager.SetDeviceAsync(owner.Id, approved.Id, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, repeated.Outcome);
        var extra = NewKey();
        var limited = await RequestAsync(bench, token, "third", extra, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.LimitReached, limited.Status);
        var revoked = await manager.SetDeviceAsync(owner.Id, approved.Id, false, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, revoked.Outcome);
        var waiting = approved.Id == first ? second : first;
        var available = await manager.SetDeviceAsync(owner.Id, waiting, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, available.Outcome);
    }

    [Fact]
    public async Task TwoInstallationsHaveIsolatedAccessAndKeepProfileIdsAcrossRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var key = NewKey();
        var second = NewKey();
        var phone = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        var laptop = await RequestAsync(bench, owner.Token, "laptop", second, ct).ConfigureAwait(false);
        var firstId = phone.DeviceId!.Value;
        var secondId = laptop.DeviceId!.Value;
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var requests = new[] { firstId, secondId, firstId, secondId }.Select(
            id => Task.Run(() => manager.SetDeviceAsync(owner.Id, id, true, ct), ct)).ToArray();
        var changes = await Task.WhenAll(requests).ConfigureAwait(false);
        Assert.All(changes, result =>
        {
            Assert.Equal(AccessOutcome.Accepted, result.Outcome);
            Assert.Equal(0, result.PendingLocal);
        });
        var before = await SnapshotAsync(bench, firstId, ct).ConfigureAwait(false);
        var neighbor = await SnapshotAsync(bench, secondId, ct).ConfigureAwait(false);
        Assert.NotEqual(before.AwgKey, neighbor.AwgKey);
        Assert.NotEqual(before.Address, neighbor.Address);
        Assert.NotEqual(before.XrayId, neighbor.XrayId);
        Assert.True(before.XrayCredential != neighbor.XrayCredential);
        var enrolled = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Allowed, enrolled.Status);
        var published = await manager.SetPublishedAsync(owner.Id, false, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, published.Outcome);
        var paused = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Unpublished, paused.Status);
        var unknown = NewKey();
        var missing = await RequestAsync(bench, owner.Token, "third", unknown, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, missing.Status);
        var same = await SnapshotAsync(bench, firstId, ct).ConfigureAwait(false);
        Assert.True(before == same);
        await manager.SetPublishedAsync(owner.Id, true, ct).ConfigureAwait(false);

        var revoked = await manager.SetDeviceAsync(owner.Id, firstId, false, ct).ConfigureAwait(false);
        Assert.Equal(0, revoked.PendingLocal);
        var denied = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Revoked, denied.Status);
        var held = await bench.Db.PersonalProfiles.AsNoTracking().Where(p => p.DeviceId == firstId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, held.Length);
        Assert.All(held, p =>
        {
            Assert.False(p.Allowed);
            Assert.False(p.Provisioned);
            Assert.Null(p.BindingId);
        });
        var survivors = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var last = Assert.Single(survivors);
        Assert.Equal(neighbor.AwgKey, last.PublicKey);
        var remaining = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(neighbor.XrayId, remaining.Id);
        var restored = await manager.SetDeviceAsync(owner.Id, firstId, true, ct).ConfigureAwait(false);
        Assert.Equal(0, restored.PendingLocal);
        var after = await SnapshotAsync(bench, firstId, ct).ConfigureAwait(false);
        var other = await SnapshotAsync(bench, secondId, ct).ConfigureAwait(false);
        Assert.Equal(before.AwgProfile, after.AwgProfile);
        Assert.Equal(before.XrayProfile, after.XrayProfile);
        Assert.NotEqual(before.AwgKey, after.AwgKey);
        Assert.NotEqual(before.XrayId, after.XrayId);
        Assert.True(before.XrayCredential != after.XrayCredential);
        Assert.True(neighbor == other);

        var disabled = await manager.SetEnabledAsync(owner.Id, false, ct).ConfigureAwait(false);
        Assert.Equal(0, disabled.PendingLocal);
        var blocked = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Blocked, blocked.Status);
        var forbidden = await manager.SetDeviceAsync(owner.Id, secondId, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Blocked, forbidden.Outcome);
        var awg = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var xray = await bench.Db.XrayClients.AnyAsync(ct).ConfigureAwait(false);
        Assert.Empty(awg);
        Assert.False(xray);
        await manager.SetDeviceAsync(owner.Id, secondId, false, ct).ConfigureAwait(false);
        var resumed = await manager.SetEnabledAsync(owner.Id, true, ct).ConfigureAwait(false);
        Assert.Equal(0, resumed.PendingLocal);
        var reactivated = await SnapshotAsync(bench, firstId, ct).ConfigureAwait(false);
        Assert.NotEqual(after.AwgKey, reactivated.AwgKey);
        Assert.True(after.XrayCredential != reactivated.XrayCredential);
        var revokedNeighbor = await RequestAsync(bench, owner.Token, "laptop", second, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Revoked, revokedNeighbor.Status);
        var url = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(owner.SubscriptionId, url.Id);
        Assert.True(url.Published);
    }

    [Fact]
    public async Task ReapprovalDrainsEveryOldInboundBeforeIssuingFreshCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var fault = new InterruptedRevocation();
        using var bench = new Bench(configure: services =>
        {
            FeedServices(services);
            services.AddKeyedScoped<IPersonalProvisioner>(AccessProtocol.Xray, (provider, _) =>
            {
                var native = provider.GetRequiredService<PersonalXrayProvisioner>();
                return new Provisioner(native, fault);
            });
        });
        var owner = await CreateAsync(bench, 0, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8444, ct).ConfigureAwait(false);
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var server = await federation.GetIdentityAsync(ct).ConfigureAwait(false);
        var extra = new PersonalTemplateTargetEntity
        {
            ServerId = server,
            InterfaceId = inbound.ToString("D"),
            Protocol = AccessProtocol.Xray,
        };
        bench.Db.PersonalTemplateTargets.Add(extra);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var key = NewKey();
        var reader = new Reader(bench, owner.SubscriptionId, owner.Token, "phone", key);
        var phone = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var device = phone.Manifest.Device;
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var ready = await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        Assert.Equal(0, ready.PendingLocal);
        var account = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var members = await bench.Db.XrayConfigurations.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, members.Length);
        Assert.All(members, m => Assert.Equal(account.Id, m.ClientId));

        fault.Interface = extra.InterfaceId;
        var removed = await manager.SetDeviceAsync(owner.Id, device, false, ct).ConfigureAwait(false);
        Assert.Equal(1, removed.PendingLocal);
        var access = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Revoked, access.Status);
        var restored = await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        Assert.Equal(2, restored.PendingLocal);
        var heldIndex = await reader.IndexAsync(ct).ConfigureAwait(false);
        var old = Assert.Single(heldIndex.Manifest.Revoked);
        var next = heldIndex.Manifest.Items.Single(item => item.Id == old.Id);
        Assert.Equal("pending", next.State);
        Assert.True(next.Generation > old.Generation);
        var confirmation = await reader.ConfirmAsync(heldIndex, ct).ConfigureAwait(false);
        Assert.Equal(409, confirmation.Status);
        var xray = bench.Db.PersonalProfiles.AsNoTracking().Where(p => p.Protocol == AccessProtocol.Xray);
        var granted = await xray.AnyAsync(p => p.Provisioned, ct).ConfigureAwait(false);
        Assert.False(granted);
        var retrying = await manager.ResumeAsync(ct).ConfigureAwait(false);
        Assert.True(retrying);
        var active = await bench.Db.XrayConfigurations.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(inbound, active.InterfaceId);
        Assert.Equal(account.Id, active.ClientId);
        fault.Interface = null;
        var resumed = await manager.ResumeAsync(ct).ConfigureAwait(false);
        Assert.False(resumed);
        var issued = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.NotEqual(account.Id, issued.Id);
        Assert.True(account.Credential != issued.Credential);
        var bindings = await bench.Db.XrayConfigurations.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, bindings.Length);
        Assert.All(bindings, b => Assert.Equal(issued.Id, b.ClientId));
        var delivered = await xray.CountAsync(p => p.Provisioned && !p.Retiring, ct).ConfigureAwait(false);
        Assert.Equal(2, delivered);
        var complete = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Empty(complete.Manifest.Revoked);
        Assert.Contains(complete.Manifest.Items, item => item.Id == old.Id
            && item.Generation == next.Generation && item.State == "ready");
    }

    [Fact]
    public async Task RetryRestoresLocalAwgWithoutProvisioningForeignInterfacesOrDuplicatingPeers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 0, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var local = await bench.Db.PersonalTemplateTargets.AsNoTracking()
            .SingleAsync(t => t.Protocol == AccessProtocol.Awg, ct).ConfigureAwait(false);
        var remote = new PersonalTemplateTargetEntity
        {
            ServerId = Guid.NewGuid(),
            Protocol = AccessProtocol.Awg,
            InterfaceId = local.InterfaceId,
        };
        bench.Db.PersonalTemplateTargets.Add(remote);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var network = bench.Services.GetRequiredService<Ledger>();
        network.Links.Clear();
        var key = NewKey();
        var phone = await RequestAsync(bench, owner.Token, "phone", key, ct).ConfigureAwait(false);
        var device = phone.DeviceId!.Value;
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var held = await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        Assert.Equal(1, held.PendingLocal);
        var original = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var peer = Assert.Single(original);
        var pending = await bench.Db.PersonalProfiles.AsNoTracking()
            .SingleAsync(p => p.ServerId == local.ServerId && p.Protocol == AccessProtocol.Awg, ct).ConfigureAwait(false);
        Assert.False(pending.Provisioned);
        var foreign = await bench.Db.PersonalProfiles.AsNoTracking()
            .SingleAsync(p => p.ServerId == remote.ServerId, ct).ConfigureAwait(false);
        Assert.Null(foreign.BindingId);
        Assert.False(foreign.Provisioned);
        var signal = await manager.WaitAsync(ct).ConfigureAwait(false);
        Assert.True(signal);
        network.Links.Add("awg1");
        var restarted = ActivatorUtilities.CreateInstance<PersonalAccessManager>(bench.Services);
        using (restarted)
        {
            var remaining = await restarted.ResumeAsync(ct).ConfigureAwait(false);
            Assert.False(remaining);
            var replay = await restarted.ReconcileAsync(owner.Id, ct).ConfigureAwait(false);
            Assert.Equal(0, replay.PendingLocal);
        }

        var saved = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var single = Assert.Single(saved);
        Assert.Equal(peer.PublicKey, single.PublicKey);
        Assert.Equal(peer.Id, single.Id);
        var localProfile = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(p => p.Id == pending.Id, ct)
            .ConfigureAwait(false);
        Assert.True(localProfile.Provisioned);
        Assert.Equal(AssignmentAction.Keep, localProfile.PendingAction);
        var untouched = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(p => p.Id == foreign.Id, ct)
            .ConfigureAwait(false);
        Assert.Equal(AssignmentAction.Create, untouched.PendingAction);
        Assert.Null(untouched.BindingId);
    }

    private sealed class InterruptedRevocation
    {
        public string? Interface { get; set; }
    }

    private sealed class Provisioner : IPersonalProvisioner
    {
        private readonly PersonalXrayProvisioner _native;
        private readonly InterruptedRevocation _failure;

        /// <summary>
        /// ctor
        /// </summary>
        public Provisioner(
            PersonalXrayProvisioner native,
            InterruptedRevocation failure)
        {
            _native = native;
            _failure = failure;
        }

        public AccessProtocol Protocol => AccessProtocol.Xray;

        public Task EnsureAsync(PersonalGrant grant, CancellationToken ct) => _native.EnsureAsync(grant, ct);

        public Task RevokeAsync(PersonalGrant grant, CancellationToken ct)
        {
            if (_failure.Interface == grant.InterfaceId)
            {
                throw new IOException("Test inbound unavailable.");
            }

            return _native.RevokeAsync(grant, ct);
        }
    }

    private static void Services(IServiceCollection services)
    {
        PersonalAwgProvisionerTests.AddHost(services);
        PersonalXrayFixture.AddServices(services);
        services.AddPersonalAccess();
    }

    private static async Task<(Guid Id, Guid SubscriptionId, string Token)> CreateAsync(
        Bench bench,
        int limit,
        CancellationToken ct)
    {
        var registry = bench.Services.GetRequiredService<PersonalOwnerRegistry>();
        var ownerId = Guid.NewGuid();
        var draft = new PersonalOwnerDraft(ownerId, "Office", null, limit, true);
        var owner = await registry.RegisterAsync(draft, ct).ConfigureAwait(false);
        var subscription = await bench.Db.PersonalSubscriptions.AsNoTracking()
            .SingleAsync(row => row.Id == owner.SubscriptionId, ct).ConfigureAwait(false);
        var provider = bench.Services.GetRequiredService<IDataProtectionProvider>();
        var protector = provider.CreateProtector("AmneziaGeo.PersonalSubscription.v1");
        var purpose = owner.SubscriptionId.ToString("D");
        var scoped = protector.CreateProtector(purpose);
        var token = scoped.Unprotect(subscription.ProtectedToken);
        return (ownerId, owner.SubscriptionId, token);
    }

    private static async Task ConfigureAsync(Bench bench, CancellationToken ct)
    {
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var local = await federation.GetIdentityAsync(ct).ConfigureAwait(false);
        var draft = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
        var config = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(config.IsOk, config.Message);
        var network = bench.Services.GetRequiredService<Ledger>();
        network.Links.Add(draft.Name);
        var address = config.Record!.Id.ToString(CultureInfo.InvariantCulture);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var id = inbound.ToString("D");
        var selection = new AccessInterface(local, AccessProtocol.Awg, address);
        var other = new AccessInterface(local, AccessProtocol.Xray, id);
        var assignments = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var targets = new InterfaceSelection[] { new(selection, 0), new(other, 1) };
        var unavailable = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(unavailable, active);
        var preview = await assignments.PreviewAsync(null, targets, signals, ct).ConfigureAwait(false);
        await bench.Db.AloneAsync(() => assignments.ApplyTemplateAsync(preview, signals, ct), ct).ConfigureAwait(false);
        bench.Db.ChangeTracker.Clear();
    }

    private static async Task<PersonalAdmission> RequestAsync(
        Bench bench,
        string token,
        string hardware,
        string key,
        CancellationToken ct)
    {
        using var scope = bench.Scopes.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<PersonalDeviceRegistry>();
        var label = "Device-" + hardware.Trim();
        return await registry.RequestAsync(token, hardware, key, label, ct).ConfigureAwait(false);
    }

    private static string NewKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexStringLower(bytes);
    }

    private static async Task<Snapshot> SnapshotAsync(Bench bench, Guid deviceId, CancellationToken ct)
    {
        var profiles = await bench.Db.PersonalProfiles.AsNoTracking()
            .Where(item => item.DeviceId == deviceId).ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, profiles.Length);
        Assert.All(profiles, item =>
        {
            Assert.True(item.Allowed);
            Assert.True(item.Provisioned);
            Assert.False(item.Retiring);
            Assert.Equal(AssignmentAction.Keep, item.PendingAction);
        });
        var awg = profiles.Single(item => item.Protocol == AccessProtocol.Awg);
        var xray = profiles.Single(item => item.Protocol == AccessProtocol.Xray);
        var id = long.Parse(awg.BindingId!, CultureInfo.InvariantCulture);
        var client = await bench.Clients.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(client);
        var config = Guid.Parse(xray.BindingId!);
        var account = await bench.Db.XrayConfigurations.AsNoTracking().Include(item => item.Client)
            .SingleAsync(item => item.Id == config && item.Ready, ct).ConfigureAwait(false);
        Assert.Equal(deviceId, account.Client.PersonalDeviceId);
        Assert.Empty(client.SubscriptionId);
        Assert.Empty(account.Client.SubscriptionId);
        var address = string.Join(",", client.Address);
        return new Snapshot(awg.Id, xray.Id, client.PublicKey, address, account.ClientId, account.Client.Credential);
    }

    private sealed record Snapshot(
        Guid AwgProfile,
        Guid XrayProfile,
        string AwgKey,
        string Address,
        Guid XrayId,
        string XrayCredential);
}
