using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task UpgradeRetainsOnlyProvenManualAssignments()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var awg = pair.Draft.Profiles[0];
        var draft = pair.Draft with { Profiles = [awg] };
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var preview = await service.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = preview.Confirmation };
        var assigned = await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        var registry = bench.Services.GetRequiredService<PersonalDeviceRegistry>();
        var token = await registry.ReadTokenAsync(assigned.OwnerId, assigned.DeviceId, ct).ConfigureAwait(false);
        Assert.NotNull(token);
        var subscription = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var hardware = new string('b', 48);
        var reader = new Reader(bench, subscription.Id, token, hardware);
        var initial = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal(2, initial.Manifest.Items.Count);
        var legacy = await LegacyDatabase.FromAsync(bench.Db, "20261229130000_ClientSettings").ConfigureAwait(false);
        await using var release = legacy.ConfigureAwait(false);
        await legacy.MigrateAsync().ConfigureAwait(false);
        await legacy.MigrateAsync().ConfigureAwait(false);
        var profiles = await legacy.Db.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var manual = Assert.Single(profiles, item => item.Adopted);
        Assert.Equal(awg.Id, manual.LegacyMember);
        var automatic = Assert.Single(profiles, item => !item.Adopted);
        Assert.Null(automatic.LegacyMember);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ReapprovalRestoresOnlyAssignedProfilesWithNewCredentials(
        bool mixed,
        bool previousDevice)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        await db.PersonalTemplateTargets.ExecuteDeleteAsync(ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposable = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var xray = pair.Draft.Profiles[1];
        var draft = mixed ? pair.Draft : pair.Draft with { Profiles = [xray] };
        var review = await AdoptionPreviewAsync(api, draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = review.Confirmation };
        var assigned = await ApplyAdoptionAsync(api, confirmed, ct).ConfigureAwait(false);
        if (previousDevice)
        {
            await ArrangePriorityHistoryAsync().ConfigureAwait(false);
        }

        var registry = bench.Services.GetRequiredService<PersonalDeviceRegistry>();
        var token = await registry.ReadTokenAsync(assigned.OwnerId, assigned.DeviceId, ct).ConfigureAwait(false);
        Assert.NotNull(token);
        var subscription = await db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var hardware = new string('a', 48);
        var reader = new Reader(bench, subscription.Id, token, hardware);
        var initial = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var count = draft.Profiles.Length;
        Assert.Equal(count, initial.Manifest.Items.Count);
        if (previousDevice)
        {
            Assert.Equal("xray", initial.Manifest.Items[0].Protocol);
            Assert.Equal(0, initial.Manifest.Items[0].Priority);
            Assert.Equal(1, initial.Manifest.Items[1].Priority);
        }

        var other = await ReserveDeviceAsync(bench, assigned.OwnerId, "Other", ct).ConfigureAwait(false);
        var proof = NewKey();
        var neighbor = new Reader(bench, subscription.Id, other.Token, "other-hardware", proof);
        var empty = await neighbor.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Empty(empty.Manifest.Items);

        var current = initial;
        var previousPeer = pair.Peer.PublicKey;
        var previousBinding = pair.Configuration;
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await DecideAsync(false, "revoke").ConfigureAwait(false);
            var revoked = await reader.IndexAsync(ct).ConfigureAwait(false);
            Assert.Equal("revoked", revoked.Manifest.State);
            Assert.Empty(revoked.Manifest.Items);
            Assert.Equal(count, revoked.Manifest.Revoked.Count);
            foreach (var item in current.Manifest.Items)
            {
                var denied = await reader.SendAsync(ct, item.Url).ConfigureAwait(false);
                Assert.Equal(404, denied.Status);
            }

            var removed = await db.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
            Assert.All(removed, item =>
            {
                Assert.False(item.Allowed);
                Assert.False(item.Provisioned);
                Assert.Null(item.LegacyMember);
                Assert.Null(item.BindingId);
            });

            await DecideAsync(true, "create").ConfigureAwait(false);
            var restored = await reader.IndexAsync(ct).ConfigureAwait(false);
            Assert.Equal("allowed", restored.Manifest.State);
            Assert.Equal(count, restored.Manifest.Items.Count);
            foreach (var before in current.Manifest.Items)
            {
                var after = Assert.Single(restored.Manifest.Items, item => item.Id == before.Id);
                Assert.Equal(before.Protocol, after.Protocol);
                Assert.Equal(before.Name, after.Name);
                Assert.Equal(before.Priority, after.Priority);
                Assert.True(after.Generation > before.Generation);
                Assert.Null(after.LegacyMember);
                Assert.Equal("ready", after.State);
                var stale = await reader.SendAsync(ct, before.Url).ConfigureAwait(false);
                Assert.Equal(412, stale.Status);
                var fresh = await reader.SendAsync(ct, after.Url).ConfigureAwait(false);
                Assert.Equal(200, fresh.Status);
            }

            var repeated = await reader.IndexAsync(ct).ConfigureAwait(false);
            Assert.Equal(restored.Tag, repeated.Tag);
            var untouched = await neighbor.IndexAsync(ct).ConfigureAwait(false);
            Assert.Equal(empty.Tag, untouched.Tag);
            var bindings = await db.XrayConfigurations.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
            var binding = Assert.Single(bindings);
            Assert.NotEqual(previousBinding, binding.Id);
            previousBinding = binding.Id;
            var peer = await db.Clients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
            var changed = peer.PublicKey != previousPeer;
            Assert.Equal(mixed, changed);
            previousPeer = peer.PublicKey;
            current = restored;
        }

        await app.StopAsync(ct).ConfigureAwait(false);

        async Task ArrangePriorityHistoryAsync()
        {
            var state = await StateAsync(api, ct).ConfigureAwait(false);
            var owner = Assert.Single(state.Owners);
            var device = Assert.Single(owner.Devices);
            var main = Assert.Single(device.Profiles, profile => profile.Protocol == "xray");
            var reserve = Assert.Single(device.Profiles, profile => profile.Protocol == "awg");
            var xrayRank = new PanelSelection(main.ServerId, main.Protocol, main.InterfaceId, 0);
            var awgRank = new PanelSelection(reserve.ServerId, reserve.Protocol, reserve.InterfaceId, 1);
            var order = OwnerEdit(owner) with { AdoptedPriorities = [xrayRank, awgRank] };
            var edit = await PreviewAsync(api, order, ct).ConfigureAwait(false);
            await ApplyAsync(api, order, edit, ct).ConfigureAwait(false);

            var retired = new PersonalDeviceEntity
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                OwnerId = owner.Id,
                HardwareHash = new string('f', 64),
                Revoked = true,
                Name = "Retired",
            };
            var history = new PersonalProfileEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = retired.Id,
                ServerId = main.ServerId,
                Protocol = AccessProtocol.Xray,
                InterfaceId = "10101010-0000-0000-0000-00000000abcd",
                Priority = 0,
                Adopted = true,
                Generation = 1,
            };
            db.PersonalDevices.Add(retired);
            db.PersonalProfiles.Add(history);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }

        async Task DecideAsync(bool allowed, string action)
        {
            var state = await StateAsync(api, ct).ConfigureAwait(false);
            var owner = Assert.Single(state.Owners);
            Assert.Empty(owner.Effective);
            var change = new PanelDraft("device", owner.Stamp, OwnerId: owner.Id, DeviceId: assigned.DeviceId, Allowed: allowed);
            var preview = await PreviewAsync(api, change, ct).ConfigureAwait(false);
            Assert.Equal(count, preview.Changes.Count);
            Assert.All(preview.Changes, entry =>
            {
                Assert.Equal(assigned.DeviceId, entry.DeviceId);
                Assert.Equal(action, entry.Action);
                if (previousDevice)
                {
                    var expected = entry.Protocol == "xray" ? 0 : 1;
                    Assert.Equal(expected, entry.Priority);
                }
            });
            await ApplyAsync(api, change, preview, ct).ConfigureAwait(false);
            if (previousDevice)
            {
                var profiles = await db.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
                var history = Assert.Single(profiles, profile => profile.DeviceId != assigned.DeviceId);
                Assert.False(history.Allowed);
                Assert.False(history.Provisioned);
                var primary = Assert.Single(profiles,
                    profile => profile.DeviceId == assigned.DeviceId && profile.Protocol == AccessProtocol.Xray);
                Assert.Equal(0, primary.Priority);
                Assert.Equal(allowed, primary.Allowed);
            }
        }
    }
}
