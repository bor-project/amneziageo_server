using System.Net;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task AdoptedPrioritiesFollowTheOwnerWithoutGrantingNewAccess()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposable = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var review = await AdoptionPreviewAsync(api, pair.Draft, ct).ConfigureAwait(false);
        var confirmed = pair.Draft with { Confirmation = review.Confirmation };
        var result = await ApplyAdoptionAsync(api, confirmed, ct).ConfigureAwait(false);
        var registry = bench.Services.GetRequiredService<PersonalDeviceRegistry>();
        var token = await registry.ReadTokenAsync(result.OwnerId, result.DeviceId, ct).ConfigureAwait(false);
        Assert.NotNull(token);
        var subscription = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var hardware = new string('a', 48);
        var reader = new Reader(bench, subscription.Id, token, hardware);
        var first = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var original = first.Manifest.Items;
        Assert.Equal(2, original.Count);
        Assert.Equal(0, original[0].Priority);
        Assert.Equal(1, original[1].Priority);
        var initial = await StateAsync(api, ct).ConfigureAwait(false);
        var owner = Assert.Single(initial.Owners);
        var awg = Assert.Single(owner.Effective, item => item.Protocol == "awg");
        var xray = Assert.Single(owner.Effective, item => item.Protocol == "xray");
        var promote = xray with { Priority = 0 };
        var reserve = awg with { Priority = 1 };
        var separate = OwnerEdit(owner) with
        {
            Excluded = [awg, xray],
            AdoptedPriorities = [reserve, promote],
        };
        var duplicate = separate with { AdoptedPriorities = [promote, awg] };
        var foreign = awg with { ServerId = Guid.NewGuid() };
        var invalid = separate with { AdoptedPriorities = [foreign] };
        await RefusedAsync(api, PreviewPath, duplicate, HttpStatusCode.BadRequest, "personal-invalid", ct)
            .ConfigureAwait(false);
        await RefusedAsync(api, PreviewPath, invalid, HttpStatusCode.BadRequest, "personal-invalid", ct)
            .ConfigureAwait(false);
        var preview = await PreviewAsync(api, separate, ct).ConfigureAwait(false);
        Assert.Empty(preview.Effective);
        Assert.Equal(2, preview.Changes.Count);
        Assert.All(preview.Changes, change => Assert.Equal("update", change.Action));
        await ApplyAsync(api, separate, preview, ct).ConfigureAwait(false);
        var state = await StateAsync(api, ct).ConfigureAwait(false);
        var saved = Assert.Single(state.Owners);
        Assert.Empty(saved.Effective);
        var device = Assert.Single(saved.Devices);
        Assert.All(device.Profiles, profile => Assert.True(profile.Adopted));
        Assert.Equal("xray", device.Profiles[0].Protocol);
        var replacement = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.True(replacement.Manifest.Version > first.Manifest.Version);
        Assert.Empty(replacement.Manifest.Revoked);
        var current = replacement.Manifest.Items;
        Assert.Equal(2, current.Count);
        for (var index = 0; index < current.Count; index++)
        {
            var before = original[1 - index];
            var after = current[index];
            Assert.Equal(before.Id, after.Id);
            Assert.Equal(before.Url, after.Url);
            Assert.Equal(before.Generation, after.Generation);
            Assert.Equal(index, after.Priority);
        }

        var next = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(replacement.Tag, next.Tag);
        var client = ClientDefaults.Fresh(pair.Peer.ConfigId, "second-awg");
        var created = await bench.Clients.AddAsync(client, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var memberId = ConfigItems.Id(created.Record!.Id);
        var key = new AdoptionKey("awg", memberId);
        var attach = new AdoptionRequest([key], saved.Id, DeviceName: "Tablet");
        var proposal = await AdoptionPreviewAsync(api, attach, ct).ConfigureAwait(false);
        var approved = attach with { Confirmation = proposal.Confirmation };
        var tablet = await ApplyAdoptionAsync(api, approved, ct).ConfigureAwait(false);
        var expanded = await StateAsync(api, ct).ConfigureAwait(false);
        var edited = Assert.Single(expanded.Owners);
        var secondDevice = Assert.Single(edited.Devices, item => item.Id == tablet.DeviceId);
        var only = Assert.Single(secondDevice.Profiles);
        Assert.Equal("awg", only.Protocol);
        Assert.Equal(1, only.Priority);
        var reset = OwnerEdit(edited) with { Excluded = [], AdoptedPriorities = [] };
        var restore = await PreviewAsync(api, reset, ct).ConfigureAwait(false);
        await ApplyAsync(api, reset, restore, ct).ConfigureAwait(false);
        var restored = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(original[0].Id, restored.Manifest.Items[0].Id);
        Assert.Equal(original[1].Id, restored.Manifest.Items[1].Id);
        await app.StopAsync(ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task ExistingOwnerCanPromoteAndReorderADelegatedReserveWithoutChangingTheTemplate()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var initial = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var owner = Assert.Single(initial.Owners);
        var main = owner.Effective[0];
        var local = owner.Effective[1];
        var remote = owner.Effective[2];
        var last = owner.Effective[3];
        var template = Assert.Single(initial.Templates, item => item.Id is null);
        var onlyMain = OwnerEdit(owner) with { Excluded = [local, remote, last] };
        var single = await ApplyOrderAsync(onlyMain).ConfigureAwait(false);
        var primary = Assert.Single(single.Manifest.Items);
        var reloaded = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var saved = Assert.Single(reloaded.Owners);
        var first = remote with { Priority = 1 };
        var second = local with { Priority = 2 };
        var add = OwnerEdit(saved) with { Included = [first, second], Excluded = [last] };
        var expanded = await ApplyOrderAsync(add).ConfigureAwait(false);
        Assert.Equal(3, expanded.Manifest.Items.Count);
        Assert.Equal(primary.Id, expanded.Manifest.Items[0].Id);
        Assert.Equal(link.ProviderId, expanded.Manifest.Items[1].Server);
        Assert.Equal(link.PublisherId, expanded.Manifest.Items[2].Server);
        var current = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var changed = Assert.Single(current.Owners);
        var promoted = remote with { Priority = 0 };
        var demoted = main with { Priority = 1 };
        var edit = OwnerEdit(changed) with { Included = [promoted, demoted, second] };
        var switched = await ApplyOrderAsync(edit).ConfigureAwait(false);
        Assert.True(switched.Manifest.Version > expanded.Manifest.Version);
        Assert.Equal(expanded.Manifest.Items[1].Id, switched.Manifest.Items[0].Id);
        Assert.Equal(primary.Id, switched.Manifest.Items[1].Id);
        Assert.Equal(expanded.Manifest.Items[2].Id, switched.Manifest.Items[2].Id);
        Assert.All(switched.Manifest.Items, item => Assert.Equal("ready", item.State));
        var updated = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var unchanged = Assert.Single(updated.Templates, item => item.Id is null);
        Assert.Equal(template.Stamp, unchanged.Stamp);
        var applied = Assert.Single(updated.Owners);
        var inherit = OwnerEdit(applied) with { Included = [], Excluded = [] };
        var restored = await ApplyOrderAsync(inherit).ConfigureAwait(false);
        Assert.Equal(4, restored.Manifest.Items.Count);
        Assert.Equal(primary.Id, restored.Manifest.Items[0].Id);
        Assert.All(restored.Manifest.Items, item => Assert.Equal(item.Order, item.Priority));

        async Task<IndexResponse> ApplyOrderAsync(PanelDraft draft)
        {
            using var scope = publisher.Scopes.CreateScope();
            var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
            var preview = await editor.PreviewAsync(draft, ct).ConfigureAwait(false);
            var accepted = draft with { Confirmation = preview.Confirmation };
            await editor.ApplyAsync(accepted, ct).ConfigureAwait(false);
            await worker.RunAsync(ct).ConfigureAwait(false);
            return await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        }
    }
}
