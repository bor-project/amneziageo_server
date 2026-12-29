using System.Net;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalPanelKeepsAnExcludedXrayInboundPendingUntilItCanBePublished()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var reader = await LegacyReaderAsync(bench, owner, "stand", ct).ConfigureAwait(false);
        var request = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var deviceId = request.Manifest.Device;
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var state = await StateAsync(api, ct).ConfigureAwait(false);
        var client = Assert.Single(state.Owners);
        var allow = new PanelDraft("device", client.Stamp, OwnerId: owner.Id, DeviceId: deviceId, Allowed: true);
        var old = await PreviewAsync(api, allow, ct).ConfigureAwait(false);
        Assert.Contains(old.Interfaces, item => item.Protocol == "xray" && item.Available);
        await ExcludeAsync(true).ConfigureAwait(false);
        var stale = allow with { Confirmation = old.Confirmation };
        await RefusedAsync(api, ApplyPath, stale, HttpStatusCode.Conflict, "personal-stale", ct)
            .ConfigureAwait(false);
        var fresh = await PreviewAsync(api, allow, ct).ConfigureAwait(false);
        Assert.Contains(fresh.Changes, item => item.Protocol == "xray" && item.Queued);
        await ApplyAsync(api, allow, fresh, ct).ConfigureAwait(false);
        var queued = await StateAsync(api, ct).ConfigureAwait(false);
        var current = Assert.Single(queued.Owners);
        var device = Assert.Single(current.Devices);
        Assert.Contains(device.Profiles, item => item.Protocol == "xray" && !item.Available
            && item.Action == "create" && !item.Provisioned);
        var pending = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Contains(pending.Manifest.Items, item => item.Protocol == "xray" && item.State == "pending");
        var update = OwnerEdit(current) with { DeviceLimit = 3 };
        var limit = await PreviewAsync(api, update, ct).ConfigureAwait(false);
        Assert.Empty(limit.Changes);
        await ExcludeAsync(false).ConfigureAwait(false);
        var retry = $"{PanelPath}/{owner.Id}/retry";
        using var applied = await api.PostAsync(retry, null, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, applied.StatusCode);
        var complete = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, complete.Manifest.Items.Count);
        Assert.All(complete.Manifest.Items, item => Assert.Equal("ready", item.State));

        var online = await StateAsync(api, ct).ConfigureAwait(false);
        var before = Assert.Single(online.Owners);
        var awg = Assert.Single(before.Effective, item => item.Protocol == "awg");
        var xray = Assert.Single(before.Effective, item => item.Protocol == "xray");
        var first = xray with { Priority = 0 };
        var second = awg with { Priority = 1 };
        var swap = OwnerEdit(before) with { Included = [first, second] };
        var promote = await PreviewAsync(api, swap, ct).ConfigureAwait(false);
        await ApplyAsync(api, swap, promote, ct).ConfigureAwait(false);
        await ExcludeAsync(true).ConfigureAwait(false);
        var offline = await StateAsync(api, ct).ConfigureAwait(false);
        var unavailable = Assert.Single(offline.Owners);
        var fallback = OwnerEdit(unavailable) with { Included = [] };
        var order = await PreviewAsync(api, fallback, ct).ConfigureAwait(false);
        Assert.Contains(order.Changes, item => item.Protocol == "xray" && item.Priority == 1 && item.Queued);
        await ApplyAsync(api, fallback, order, ct).ConfigureAwait(false);
        var switched = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal("awg", switched.Manifest.Items[0].Protocol);
        Assert.Equal(0, switched.Manifest.Items[0].Priority);
        Assert.Equal("ready", switched.Manifest.Items[0].State);
        Assert.Empty(switched.Manifest.Revoked);
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task ExcludeAsync(bool excluded)
        {
            using var scope = app.Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<XrayInterfaceService>();
            var inventory = await service.ListAsync(true, ct).ConfigureAwait(false);
            var entry = Assert.Single(inventory.Items);
            var fields = entry.Fields! with { ExcludeFromSubscription = excluded };
            var edit = new XrayInterfaceRequest(entry.Id, "edit", entry.PanelId, entry.InboundId,
                fields, null, entry.Revision, null);
            var review = await service.PreviewAsync(edit, ct).ConfigureAwait(false);
            var save = edit with { Revision = review.Revision };
            var saved = await service.ApplyAsync(save, ct).ConfigureAwait(false);
            Assert.Equal("recorded", saved.State);
        }
    }

    [Fact]
    public async Task PersonalPanelShowsPendingRetryAppliedVersionAndRevocationForTheSameDevice()
    {
        const string hardware = "first-panel-test-installation";
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var key = NewKey();
        var reader = await LegacyReaderAsync(bench, owner, hardware, ct, key).ConfigureAwait(false);
        var pending = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var id = pending.Manifest.Device;
        var extra = await LegacyReaderAsync(bench, owner, "second-panel-test-installation", ct).ConfigureAwait(false);
        var other = await extra.IndexAsync(ct, true).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);

        var initial = await ReadOwnerAsync().ConfigureAwait(false);
        Assert.Equal(2, initial.Devices.Count);
        var applicant = initial.Devices.Single(item => item.Id == id);
        Assert.False(applicant.Allowed);
        Assert.False(applicant.Revoked);
        Assert.NotNull(applicant.LastSeenUtc);
        Assert.Equal(pending.Manifest.Version, applicant.PublishedRevision);
        Assert.Equal(0, applicant.AppliedRevision);
        Assert.Empty(applicant.Profiles);
        var permit = new PanelDraft("device", initial.Stamp, OwnerId: owner.Id, DeviceId: id, Allowed: true);
        var preview = await PreviewAsync(api, permit, ct).ConfigureAwait(false);
        Assert.Equal(2, preview.Changes.Count);
        Assert.All(preview.Changes, change =>
        {
            Assert.Equal(id, change.DeviceId);
            Assert.Equal("create", change.Action);
        });

        var network = bench.Services.GetRequiredService<Ledger>();
        network.Refuses = "firewall";
        await ApplyAsync(api, permit, preview, ct).ConfigureAwait(false);
        var incomplete = await ReadOwnerAsync().ConfigureAwait(false);
        var admitted = incomplete.Devices.Single(item => item.Id == id);
        Assert.True(admitted.Allowed);
        Assert.Contains(admitted.Profiles, item => item.Protocol == "awg" && item.Action == "create");
        Assert.Contains(admitted.Profiles, item => item.Protocol == "xray" && item.Provisioned);
        var partial = await reader.IndexAsync(ct).ConfigureAwait(false);
        var refused = await reader.ConfirmAsync(partial, ct).ConfigureAwait(false);
        Assert.Equal(409, refused.Status);
        var over = permit with { Stamp = incomplete.Stamp, DeviceId = other.Manifest.Device };
        await RefusedAsync(api, PreviewPath, over, HttpStatusCode.Conflict, "personal-limit", ct)
            .ConfigureAwait(false);

        network.Refuses = string.Empty;
        var retry = $"{PanelPath}/{owner.Id}/retry";
        using var resumed = await api.PostAsync(retry, null, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, resumed.StatusCode);
        using var repeated = await api.PostAsync(retry, null, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        var ready = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, ready.Manifest.Items.Count);
        Assert.All(ready.Manifest.Items, item => Assert.Equal("ready", item.State));
        var delivered = await ReadOwnerAsync().ConfigureAwait(false);
        var latest = delivered.Devices.Single(item => item.Id == id);
        Assert.Equal(2, latest.Profiles.Count);
        Assert.All(latest.Profiles, profile =>
        {
            Assert.Contains(admitted.Profiles, row => row.Id == profile.Id);
            Assert.True(profile.Allowed);
            Assert.True(profile.Provisioned);
            Assert.Equal("keep", profile.Action);
        });
        Assert.Equal(ready.Manifest.Version, latest.PublishedRevision);
        Assert.Equal(0, latest.AppliedRevision);
        var applied = await reader.ConfirmAsync(ready, ct).ConfigureAwait(false);
        Assert.Equal(204, applied.Status);
        var confirmed = await ReadOwnerAsync().ConfigureAwait(false);
        var synced = confirmed.Devices.Single(item => item.Id == id);
        Assert.Equal(ready.Manifest.Version, synced.AppliedRevision);
        Assert.False(synced.AwaitingPublication);

        var revoke = permit with { Stamp = confirmed.Stamp, Allowed = false };
        var affected = await PreviewAsync(api, revoke, ct).ConfigureAwait(false);
        Assert.Equal(2, affected.Changes.Count);
        Assert.All(affected.Changes, change => Assert.Equal("revoke", change.Action));
        await ApplyAsync(api, revoke, affected, ct).ConfigureAwait(false);
        var ownerAfter = await ReadOwnerAsync().ConfigureAwait(false);
        var withdrawn = ownerAfter.Devices.Single(item => item.Id == id);
        Assert.True(withdrawn.Revoked);
        Assert.False(withdrawn.Allowed);
        Assert.True(withdrawn.AwaitingPublication);
        var inaccessible = await reader.SendAsync(ct, ready.Manifest.Items[0].Url).ConfigureAwait(false);
        Assert.Equal(404, inaccessible.Status);
        var revoked = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal("revoked", revoked.Manifest.State);
        Assert.Empty(revoked.Manifest.Items);
        Assert.Equal(2, revoked.Manifest.Revoked.Count);
        var report = await reader.ConfirmAsync(revoked, ct).ConfigureAwait(false);
        Assert.Equal(204, report.Status);
        var final = await ReadOwnerAsync().ConfigureAwait(false);
        var acknowledged = final.Devices.Single(item => item.Id == id);
        Assert.Equal(revoked.Manifest.Version, acknowledged.AppliedRevision);
        Assert.False(acknowledged.AwaitingPublication);
        var waiting = final.Devices.Single(item => item.Id == other.Manifest.Device);
        Assert.False(waiting.Allowed);
        Assert.False(waiting.Revoked);
        Assert.Empty(waiting.Profiles);
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task<PanelOwner> ReadOwnerAsync()
        {
            var state = await StateAsync(api, ct, owner.Token, hardware, key).ConfigureAwait(false);
            return Assert.Single(state.Owners);
        }
    }
}
