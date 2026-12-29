using System.Globalization;
using System.Net;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalPanelRechecksTwoOwnersAndKeepsIndividualExclusions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var first = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var second = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var manager = app.Services.GetRequiredService<PersonalAccessManager>();
        var left = await AdmitAsync(bench, manager, first, ct).ConfigureAwait(false);
        var right = await AdmitAsync(bench, manager, second, ct).ConfigureAwait(false);

        var initial = await StateAsync(api, ct, first.Token, second.Token).ConfigureAwait(false);
        var template = initial.Templates.Single(item => item.Id is null);
        var awg = template.Selection.Single(item => item.Protocol == "awg");
        var xray = template.Selection.Single(item => item.Protocol == "xray");
        var reordered = awg with { Priority = 1 };
        var edit = new PanelDraft("template", template.Stamp) { Selection = [reordered] };
        var preview = await PreviewAsync(api, edit, ct).ConfigureAwait(false);
        Assert.Equal(2, preview.OwnerCount);
        Assert.Equal(2, preview.DeviceCount);
        Assert.Equal(4, preview.Changes.Count);
        Assert.Contains(preview.Changes, change => change.DeviceId == left && change.Action == "revoke");
        Assert.Contains(preview.Changes, change => change.DeviceId == right && change.Action == "revoke");
        var unchanged = await bench.Db.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, unchanged.Length);
        Assert.All(unchanged, row =>
        {
            Assert.True(row.Allowed);
            Assert.True(row.Provisioned);
        });

        var personal = initial.Owners.Single(item => item.Id == first.Id);
        var foreign = new PanelDraft("device", personal.Stamp, OwnerId: personal.Id, DeviceId: right, Allowed: false);
        await RefusedAsync(api, PreviewPath, foreign, HttpStatusCode.NotFound, "personal-missing", ct)
            .ConfigureAwait(false);
        var exception = OwnerEdit(personal) with { Excluded = [xray] };
        var own = await PreviewAsync(api, exception, ct).ConfigureAwait(false);
        var removed = Assert.Single(own.Changes);
        Assert.Equal(left, removed.DeviceId);
        Assert.Equal("revoke", removed.Action);
        Assert.Equal("xray", removed.Protocol);
        await ApplyAsync(api, exception, own, ct).ConfigureAwait(false);
        var stale = edit with { Confirmation = preview.Confirmation };
        await RefusedAsync(api, ApplyPath, stale, HttpStatusCode.Conflict, "personal-stale", ct)
            .ConfigureAwait(false);

        var partial = await StateAsync(api, ct).ConfigureAwait(false);
        var original = partial.Templates.Single(item => item.Id is null);
        Assert.Equal(2, original.Selection.Count);
        var kept = partial.Owners.Single(row => row.Id == second.Id);
        Assert.Equal(2, kept.Effective.Count);
        var current = edit with { Stamp = original.Stamp };
        var fresh = await PreviewAsync(api, current, ct).ConfigureAwait(false);
        Assert.Equal(3, fresh.Changes.Count);
        Assert.Contains(fresh.Changes, change => change.DeviceId == left && change.Action == "update");
        Assert.Contains(fresh.Changes, change => change.DeviceId == right && change.Action == "update");
        var revoke = Assert.Single(fresh.Changes, change => change.Action == "revoke");
        Assert.Equal(right, revoke.DeviceId);
        await ApplyAsync(api, current, fresh, ct).ConfigureAwait(false);

        var saved = await StateAsync(api, ct).ConfigureAwait(false);
        var overridden = saved.Owners.Single(row => row.Id == first.Id);
        var exclusion = Assert.Single(overridden.Excluded);
        Assert.Equal(xray.InterfaceId, exclusion.InterfaceId);
        Assert.All(saved.Owners, row =>
        {
            var assigned = Assert.Single(row.Effective);
            Assert.Equal(awg.InterfaceId, assigned.InterfaceId);
            Assert.Equal(1, assigned.Priority);
        });
        var profiles = await bench.Db.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, profiles.Length);
        Assert.All(profiles, profile =>
        {
            var previous = unchanged.Single(item => item.Id == profile.Id);
            Assert.Equal(previous.DeviceId, profile.DeviceId);
            Assert.Equal(previous.Protocol, profile.Protocol);
            var expected = previous.Protocol == AccessProtocol.Awg;
            Assert.Equal(expected, profile.Allowed);
            Assert.Equal(AssignmentAction.Keep, profile.PendingAction);
        });
        await app.StopAsync(ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task PersonalPanelMovesTheExistingAwgClientToTheNewTemplateWithoutDuplicatingItsProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var draft = new ClientTemplate { Name = "Home" };
        var template = await bench.Templates.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(template.IsOk, template.Message);
        var templateId = template.Record!.Id;
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var manager = app.Services.GetRequiredService<PersonalAccessManager>();
        var deviceId = await AdmitAsync(bench, manager, owner, ct).ConfigureAwait(false);
        var initial = await StateAsync(api, ct).ConfigureAwait(false);
        var original = initial.Templates.Single(item => item.Id is null);
        var target = initial.Templates.Single(item => item.Id == templateId);
        var selection = original.Selection.ToArray();
        var edit = new PanelDraft("template", target.Stamp, templateId, selection);
        var copy = await PreviewAsync(api, edit, ct).ConfigureAwait(false);
        await ApplyAsync(api, edit, copy, ct).ConfigureAwait(false);
        var before = await StateAsync(api, ct).ConfigureAwait(false);
        var prior = await SnapshotAsync(bench, deviceId, ct).ConfigureAwait(false);
        var current = Assert.Single(before.Owners);
        var move = OwnerEdit(current) with { TemplateId = templateId };
        var preview = await PreviewAsync(api, move, ct).ConfigureAwait(false);
        Assert.Contains(preview.Changes, item => item.Protocol == "awg" && item.Action == "update");
        await ApplyAsync(api, move, preview, ct).ConfigureAwait(false);
        var after = await SnapshotAsync(bench, deviceId, ct).ConfigureAwait(false);
        var preserved = prior == after;
        Assert.True(preserved);
        var binding = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(p => p.Id == prior.AwgProfile, ct)
            .ConfigureAwait(false);
        var id = long.Parse(binding.BindingId!, CultureInfo.InvariantCulture);
        var client = await bench.Clients.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(client);
        Assert.Equal(templateId, client.TemplateId);
        var subscription = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(owner.SubscriptionId, subscription.Id);
        await app.StopAsync(ct).ConfigureAwait(false);
    }

    private static async Task<Guid> AdmitAsync(
        Bench bench,
        PersonalAccessManager manager,
        (Guid Id, Guid SubscriptionId, string Token) owner,
        CancellationToken ct)
    {
        var reader = await PreparedReaderAsync(bench, owner, "panel-device", ct).ConfigureAwait(false);
        var pending = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var id = pending.Manifest.Device;
        var admitted = await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, admitted.Outcome);
        Assert.Equal(0, admitted.PendingLocal);
        return id;
    }
}
