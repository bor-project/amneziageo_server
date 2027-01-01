using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PreparedDeviceRejectsUnknownInstallationsAndCompetingClaims()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var phone = await ReserveDeviceAsync(bench, owner.Id, "Телефон", ct).ConfigureAwait(false);
        var laptop = await ReserveDeviceAsync(bench, owner.Id, "Ноутбук", ct).ConfigureAwait(false);
        Assert.NotEqual(phone.Token, laptop.Token);
        var denied = await Assert.ThrowsAsync<PanelFault>(
            () => ReserveDeviceAsync(bench, owner.Id, "Планшет", ct)).ConfigureAwait(false);
        Assert.Equal("personal-limit", denied.Code);
        var first = NewKey();
        var second = NewKey();
        var wrong = NewKey();
        await RejectAsync(wrong, "phone", first).ConfigureAwait(false);
        await RejectAsync(owner.Token, "phone", first).ConfigureAwait(false);
        await RejectAsync(phone.Token, "phone,tablet", first).ConfigureAwait(false);
        await RejectAsync(phone.Token, "phone", phone.Token).ConfigureAwait(false);
        var one = Task.Run(() => RequestAsync(bench, phone.Token, " phone ", first, ct), ct);
        var two = Task.Run(() => RequestAsync(bench, phone.Token, "other", second, ct), ct);
        var results = await Task.WhenAll(one, two).ConfigureAwait(false);
        var winner = Assert.Single(results, item => item.Status == AdmissionStatus.Allowed);
        Assert.True(winner.BoundNow);
        Assert.Equal(owner.Id, winner.OwnerId);
        Assert.Equal(phone.Id, winner.DeviceId);
        Assert.Single(results, item => item.Status == AdmissionStatus.Denied);
        var hardware = results[0].BoundNow ? "phone" : "other";
        var key = results[0].BoundNow ? first : second;
        var other = results[0].BoundNow ? second : first;
        var requests = Enumerable.Range(0, 5).Select(_ => Task.Run(
            () => RequestAsync(bench, phone.Token, hardware, key, ct), ct)).ToArray();
        var replies = await Task.WhenAll(requests).ConfigureAwait(false);
        var distinct = replies.Distinct();
        var repeated = Assert.Single(distinct);
        Assert.False(repeated.BoundNow);
        Assert.Equal(phone.Id, repeated.DeviceId);
        await RejectAsync(phone.Token, hardware, other).ConfigureAwait(false);
        await RejectAsync(phone.Token, "laptop", key).ConfigureAwait(false);
        await RejectAsync(laptop.Token, hardware, other).ConfigureAwait(false);
        await RejectAsync(laptop.Token, "laptop", key).ConfigureAwait(false);
        await RejectAsync(owner.Token, hardware, key).ConfigureAwait(false);
        var allowed = await RequestAsync(bench, laptop.Token, "laptop", other, ct).ConfigureAwait(false);
        Assert.Equal(laptop.Id, allowed.DeviceId);
        var devices = await bench.Db.PersonalDevices.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, devices.Length);
        var stored = devices.Single(d => d.Id == phone.Id);
        Assert.Equal("Телефон", stored.Name);
        Assert.Equal(64, stored.HardwareHash.Length);
        Assert.Equal(64, stored.InstallationHash!.Length);
        Assert.NotEqual(key, stored.InstallationHash);
        Assert.NotEqual(phone.Token, stored.TokenHash);
        Assert.NotEqual(phone.Token, stored.ProtectedToken);
        Assert.NotNull(stored.LastSeenUtc);
        var stranger = await CreateAsync(bench, 0, ct).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var rejected = await manager.SetDeviceAsync(stranger.Id, phone.Id, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.NotFound, rejected.Outcome);
        var isolated = await ReserveDeviceAsync(bench, stranger.Id, "Телефон", ct).ConfigureAwait(false);
        var shared = await RequestAsync(bench, isolated.Token, hardware, key, ct).ConfigureAwait(false);
        Assert.Equal(isolated.Id, shared.DeviceId);

        async Task RejectAsync(
            string token,
            string hwid,
            string proof)
        {
            var result = await RequestAsync(bench, token, hwid, proof, ct).ConfigureAwait(false);
            Assert.Equal(AdmissionStatus.Denied, result.Status);
            Assert.Null(result.DeviceId);
        }
    }

    [Fact]
    public async Task ConcurrentDeviceCreationReservesOneSlotAndRevocationClosesTheInvitation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var first = Task.Run(() => CreateSlotAsync("phone"), ct);
        var second = Task.Run(() => CreateSlotAsync("laptop"), ct);
        var results = await Task.WhenAll(first, second).ConfigureAwait(false);
        var slot = Assert.Single(results, result => result.HasValue)!.Value;
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var revoked = await manager.SetDeviceAsync(owner.Id, slot.Id, false, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, revoked.Outcome);
        var key = NewKey();
        var missing = await RequestAsync(bench, slot.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, missing.Status);
        var extra = await ReserveDeviceAsync(bench, owner.Id, "tablet", ct).ConfigureAwait(false);
        var denied = await manager.SetDeviceAsync(owner.Id, slot.Id, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.LimitReached, denied.Outcome);
        var allowed = await RequestAsync(bench, extra.Token, "phone", key, ct).ConfigureAwait(false);
        Assert.Equal(extra.Id, allowed.DeviceId);

        async Task<(Guid Id, string Token)?> CreateSlotAsync(string name)
        {
            var result = default((Guid Id, string Token)?);
            var failure = await Record.ExceptionAsync(async () =>
            {
                result = await ReserveDeviceAsync(bench, owner.Id, name, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            if (failure is not null)
            {
                var fault = Assert.IsType<PanelFault>(failure);
                Assert.Equal("personal-limit", fault.Code);
            }

            return result;
        }
    }

    [Fact]
    public async Task PanelCreatesOneDeviceAndRenamesItsProfilesWithoutChangingCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var writer = PanelClient(bench, app, Scopes.ManageClients, Scopes.ReadState);
        using var observer = PanelClient(bench, app, Scopes.ReadState);
        var path = $"{PanelPath}/{owner.Id}/devices";
        var initial = await CurrentAsync().ConfigureAwait(false);
        var body = new PanelName(" Ноутбук ", initial.Stamp);
        using var unauthorized = await observer.PostAsJsonAsync(path, body, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        using var issued = await writer.PostAsJsonAsync(path, body, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var created = await issued.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        var id = created.GetProperty("id").GetGuid();
        var prepared = await CurrentAsync().ConfigureAwait(false);
        var slot = Assert.Single(prepared.Devices);
        Assert.Equal(id, slot.Id);
        Assert.Equal("Ноутбук", slot.Name);
        Assert.True(slot.Invitable);
        Assert.False(slot.Bound);
        Assert.Empty(slot.Profiles);
        var duplicate = new PanelName("ноутбук", prepared.Stamp);
        using var same = await writer.PostAsJsonAsync(path, duplicate, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Conflict, same.StatusCode);
        var devicePath = $"{path}/{id}";
        var registry = bench.Services.GetRequiredService<PersonalDeviceRegistry>();
        var token = await registry.ReadTokenAsync(owner.Id, id, ct).ConfigureAwait(false);
        Assert.NotNull(token);
        var reader = new Reader(bench, owner.SubscriptionId, token, "hwid-office");
        var first = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal("allowed", first.Manifest.State);
        Assert.Equal(id, first.Manifest.Device);
        Assert.Equal(2, first.Manifest.Items.Count);
        Assert.All(first.Manifest.Items, item => Assert.Equal("ready", item.State));
        var before = await SnapshotAsync(bench, id, ct).ConfigureAwait(false);
        var current = await CurrentAsync().ConfigureAwait(false);
        var bound = Assert.Single(current.Devices);
        Assert.True(bound.Bound);
        var edit = new PanelName("Мой ноутбук", current.Stamp);
        using var denied = await observer.PutAsJsonAsync(devicePath, edit, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var renamed = await writer.PutAsJsonAsync(devicePath, edit, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, renamed.StatusCode);
        var conflict = edit with { Name = "Another laptop" };
        using var stale = await writer.PutAsJsonAsync(devicePath, conflict, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var saved = await CurrentAsync().ConfigureAwait(false);
        Assert.Equal(current.Name, saved.Name);
        var changed = Assert.Single(saved.Devices);
        Assert.Equal("Мой ноутбук", changed.Name);
        foreach (var item in changed.Profiles)
        {
            var profilePath = $"{devicePath}/profiles/{item.Id}";
            var latest = await CurrentAsync().ConfigureAwait(false);
            var empty = new PanelName(" ", latest.Stamp);
            using var invalid = await writer.PutAsJsonAsync(profilePath, empty, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            var name = new PanelName($"VPN {item.Protocol}", latest.Stamp);
            using var forbidden = await observer.PutAsJsonAsync(profilePath, name, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var updated = await writer.PutAsJsonAsync(profilePath, name, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        }

        var reviewed = await CurrentAsync().ConfigureAwait(false);
        var second = new PanelName("Телефон", reviewed.Stamp);
        using var extra = await writer.PostAsJsonAsync(path, second, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, extra.StatusCode);
        var currentToken = await registry.ReadTokenAsync(owner.Id, id, ct).ConfigureAwait(false);
        Assert.True(token == currentToken);
        var final = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.True(final.Manifest.Version > first.Manifest.Version);
        foreach (var original in first.Manifest.Items)
        {
            var expected = original with { Name = $"VPN {original.Protocol}" };
            Assert.Contains(expected, final.Manifest.Items);
        }

        var restored = await SnapshotAsync(bench, id, ct).ConfigureAwait(false);
        Assert.True(before == restored);
        var latestState = await CurrentAsync().ConfigureAwait(false);
        Assert.Equal(2, latestState.Devices.Count);
        var other = latestState.Devices.Single(d => d.Id != id);
        Assert.Equal("Телефон", other.Name);
        Assert.Empty(other.Profiles);
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task<PanelOwner> CurrentAsync()
        {
            var state = await StateAsync(writer, ct, owner.Token, "hwid-office").ConfigureAwait(false);
            return Assert.Single(state.Owners);
        }
    }

    [Fact]
    public async Task RenameStandaloneXrayKeepsTheSiblingNameProviderAndSubscription()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var left = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var right = await PersonalXrayFixture.AddInboundAsync(bench, 8444, ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var client = Guid.NewGuid();
        var extra = Guid.NewGuid();
        var first = new XrayConfigurationRequest(client, "Client", null);
        var second = new XrayConfigurationRequest(extra, null, null, client);
        var ready = await service.CreateAsync(left, first, ct).ConfigureAwait(false);
        Assert.True(ready);
        var attached = await service.CreateAsync(right, second, ct).ConfigureAwait(false);
        Assert.True(attached);
        var old = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var rename = new XrayConfigurationName("Дом", "Client");
        var error = await service.RenameAsync(extra, rename, ct).ConfigureAwait(false);
        Assert.Null(error);
        var stale = rename with { Name = "Work" };
        var conflict = await service.RenameAsync(extra, stale, ct).ConfigureAwait(false);
        Assert.Equal("personal-changed", conflict?.Code);
        var duplicate = await service.RenameAsync(client, rename, ct).ConfigureAwait(false);
        Assert.Equal("personal-duplicate", duplicate?.Code);
        var after = await service.ReadClientAsync(client, ct).ConfigureAwait(false);
        Assert.Equal("Client", after.Name);
        Assert.Equal(2, after.Configurations.Count);
        Assert.Contains(after.Configurations, row => row.Id == client && row.Name == "Client");
        Assert.Contains(after.Configurations, row => row.Id == extra && row.Name == "Дом");
        var saved = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.True(old.Credential == saved.Credential && old.SubscriptionId == saved.SubscriptionId);
        Assert.Equal(old.ProviderEmail, saved.ProviderEmail);
    }

    [Fact]
    public async Task InterruptedFirstImportWakesTheWorkerForCommittedAssignments()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var slot = await ReserveDeviceAsync(bench, owner.Id, "Work", ct).ConfigureAwait(false);
        var proof = NewKey();
        var admission = await RequestAsync(bench, slot.Token, "hardware", proof, ct).ConfigureAwait(false);
        Assert.True(admission.BoundNow);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => manager.ReconcileAsync(owner.Id, cancellation.Token)).ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(5);
        var resumed = await manager.WaitAsync(ct).AsTask().WaitAsync(timeout, ct).ConfigureAwait(false);
        Assert.True(resumed);
        var pending = await manager.ResumeAsync(ct).ConfigureAwait(false);
        Assert.False(pending);
        var reader = new Reader(bench, owner.SubscriptionId, slot.Token, "hardware", proof);
        var ready = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, ready.Manifest.Items.Count);
        Assert.All(ready.Manifest.Items, item => Assert.Equal("ready", item.State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationIsIsolatedBetweenLegacyAndPersonalLinks(bool revokeLegacy)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var legacy = await LegacyReaderAsync(bench, owner, "hardware-first", ct).ConfigureAwait(false);
        var pending = await legacy.IndexAsync(ct).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, pending.Manifest.Device, true, ct).ConfigureAwait(false);
        var slot = await ReserveDeviceAsync(bench, owner.Id, "Work", ct).ConfigureAwait(false);
        var key = NewKey();
        var current = new Reader(bench, owner.SubscriptionId, slot.Token, "hardware-second", key);
        var usage = current.Root + "/usage?format=mixed";
        var lookup = await current.SendAsync(ct, usage, enroll: true).ConfigureAwait(false);
        Assert.Equal(404, lookup.Status);
        var head = await current.SendAsync(ct, method: "HEAD", enroll: true).ConfigureAwait(false);
        Assert.Equal(404, head.Status);
        var unbound = await current.SendAsync(ct).ConfigureAwait(false);
        Assert.Equal(404, unbound.Status);
        var imported = await current.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal(slot.Id, imported.Manifest.Device);
        var wrongLink = new Reader(bench, owner.SubscriptionId, owner.Token, "hardware-second", key);
        var refused = await wrongLink.SendAsync(ct, enroll: true).ConfigureAwait(false);
        Assert.Equal(404, refused.Status);

        var removed = revokeLegacy ? legacy : current;
        var neighbor = revokeLegacy ? current : legacy;
        var before = await removed.IndexAsync(ct).ConfigureAwait(false);
        var retained = await neighbor.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, before.Manifest.Items.Count);
        Assert.Equal(2, retained.Manifest.Items.Count);
        var id = before.Manifest.Device;
        await manager.SetDeviceAsync(owner.Id, id, false, ct).ConfigureAwait(false);
        var result = await removed.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal("revoked", result.Manifest.State);
        Assert.Empty(result.Manifest.Items);
        Assert.Equal(2, result.Manifest.Revoked.Count);
        var denied = await removed.SendAsync(ct, usage).ConfigureAwait(false);
        Assert.Equal(404, denied.Status);
        var stale = await removed.ConfirmAsync(before, ct).ConfigureAwait(false);
        Assert.Equal(412, stale.Status);
        var acknowledged = await removed.ConfirmAsync(result, ct).ConfigureAwait(false);
        Assert.Equal(204, acknowledged.Status);
        foreach (var item in before.Manifest.Items)
        {
            var gone = await removed.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(404, gone.Status);
            var isolated = await neighbor.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(404, isolated.Status);
        }

        var unchanged = await neighbor.SendAsync(ct, tag: retained.Tag).ConfigureAwait(false);
        Assert.Equal(304, unchanged.Status);
        foreach (var item in retained.Manifest.Items)
        {
            var active = await neighbor.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(200, active.Status);
        }
    }

    [Fact]
    public async Task LegacyOwnerTokenAuthenticatesOnlyItsExistingDeviceAfterUpgrade()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var proof = NewKey();
        var legacy = await LegacyReaderAsync(bench, owner, "hardware", ct, proof).ConfigureAwait(false);
        var pending = await legacy.IndexAsync(ct).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var id = pending.Manifest.Device;
        var decision = await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, decision.Outcome);

        var upgraded = await LegacyDatabase.FromAsync(bench.Db, "20261228180000_PersonalTraffic").ConfigureAwait(false);
        await using var release = upgraded.ConfigureAwait(false);
        await upgraded.UpgradeAsync(ct).ConfigureAwait(false);
        await upgraded.UpgradeAsync(ct).ConfigureAwait(false);
        var db = upgraded.Db;
        var composition = bench.Services.GetRequiredService<IPersonalComposition>();
        var assignments = new PersonalAssignmentStore(db, composition);
        var protection = bench.Services.GetRequiredService<IDataProtectionProvider>();
        var clock = bench.Services.GetRequiredService<TimeProvider>();
        var registry = new PersonalDeviceRegistry(db, clock, protection, assignments);
        var accepted = await registry.RequestAsync(owner.Token, "hardware", proof, null, ct, owner.SubscriptionId)
            .ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Allowed, accepted.Status);
        Assert.Equal(id, accepted.DeviceId);
        Assert.False(accepted.BoundNow);
        var unavailable = await registry.ReadTokenAsync(owner.Id, id, ct).ConfigureAwait(false);
        Assert.Null(unavailable);
        var next = NewKey();
        var denied = await registry.RequestAsync(owner.Token, "new", next, "phone", ct, owner.SubscriptionId)
            .ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, denied.Status);
        var count = await db.PersonalDevices.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(1, count);
        var prepared = await registry.PrepareAsync(owner.Id, "Personal", ct).ConfigureAwait(false);
        var old = await registry.RequestAsync(owner.Token, "new", next, "phone", ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, old.Status);
        var stored = await db.PersonalDevices.AsNoTracking().SingleAsync(d => d.Id == prepared.Id, ct).ConfigureAwait(false);
        Assert.Null(stored.InstallationHash);
        Assert.Null(stored.LastSeenUtc);
    }

    private static async Task<(Guid Id, string Token)> ReserveDeviceAsync(
        Bench bench,
        Guid ownerId,
        string name,
        CancellationToken ct)
    {
        using var scope = bench.Scopes.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<PersonalDeviceRegistry>();
        var slot = await registry.PrepareAsync(ownerId, name, ct).ConfigureAwait(false);
        var token = await registry.ReadTokenAsync(ownerId, slot.Id, ct).ConfigureAwait(false);
        Assert.NotNull(token);
        return (slot.Id, token);
    }

    private static async Task<Reader> PreparedReaderAsync(
        Bench bench,
        (Guid Id, Guid SubscriptionId, string Token) owner,
        string hardware,
        CancellationToken ct)
    {
        var label = $"Device-{Guid.NewGuid():N}";
        var slot = await ReserveDeviceAsync(bench, owner.Id, label, ct).ConfigureAwait(false);
        return new Reader(bench, owner.SubscriptionId, slot.Token, hardware);
    }

    private static async Task<Reader> LegacyReaderAsync(
        Bench bench,
        (Guid Id, Guid SubscriptionId, string Token) owner,
        string hardware,
        CancellationToken ct,
        string? proof = null)
    {
        var key = proof ?? NewKey();
        var old = new PersonalDeviceEntity
        {
            Id = Guid.NewGuid(),
            OwnerId = owner.Id,
            HardwareHash = Fingerprint("hardware", hardware),
            InstallationHash = Fingerprint("installation", key),
            Name = $"Legacy-{Guid.NewGuid():N}",
        };
        bench.Db.PersonalDevices.Add(old);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        bench.Db.Entry(old).State = EntityState.Detached;
        return new Reader(bench, owner.SubscriptionId, owner.Token, hardware, key);

        string Fingerprint(string kind, string value)
        {
            var input = $"{owner.Id:N}/{kind}/{value}";
            var bytes = RefreshTokenStore.Fingerprint(input);
            return Convert.ToHexStringLower(bytes);
        }
    }
}
