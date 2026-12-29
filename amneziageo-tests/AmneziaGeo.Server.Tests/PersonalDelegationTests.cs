using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalDelegationNeedsAnExplicitGrantForEachInterface()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        await ConfigureAsync(provider, ct).ConfigureAwait(false);
        await link.ConnectAsync(publisher, provider, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var initial = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        Assert.Empty(initial.Interfaces);

        var available = await GrantInterfacesAsync(provider, link.PublisherId, ct, awgOnly: true).ConfigureAwait(false);
        await worker.RunAsync(ct).ConfigureAwait(false);
        var updated = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var published = Assert.Single(updated.Interfaces);
        Assert.True(published.Available);
        Assert.False(published.Local);
        Assert.Equal(link.ProviderId, published.ServerId);
        Assert.Equal("awg", published.Protocol);

        var other = Assert.Single(available, item => item.Protocol == "xray");
        var exchange = publisher.Services.GetRequiredService<IPersonalExchange>();
        var issued = await provider.Db.Set<InterfaceGrantEntity>().AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var wrong = new DelegationRequest("create", id, 1, other.Protocol, other.InterfaceId, issued.Id);
        var denied = await exchange.SendAsync(link.ProviderId, wrong, ct).ConfigureAwait(false);
        Assert.False(denied is { Status: "ok" });
        var unrecorded = await provider.Db.Set<DelegatedProfileEntity>().AnyAsync(ct).ConfigureAwait(false);
        Assert.False(unrecorded);
        var noAccount = await provider.Db.XrayClients.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(noAccount);
    }

    [Fact]
    public async Task PersonalDelegationRecoversLostCreatesWithoutDuplicatingProfiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        link.Disconnected = true;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var remote = provider.Db.Set<DelegatedProfileEntity>().AsNoTracking();
        var untouched = await remote.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(untouched);
        var delayed = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        CheckPartialIndex(delayed.Manifest, link);

        link.Disconnected = false;
        link.LoseAcknowledgement = true;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var held = await remote.Where(row => row.Provisioned).ToArrayAsync(ct).ConfigureAwait(false);
        Assert.NotEmpty(held);
        var waiting = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(waiting, row =>
        {
            Assert.Equal(AssignmentAction.Create, row.PendingAction);
            Assert.False(row.Provisioned);
        });
        link.LoseAcknowledgement = false;
        using var services = link.Reopen(publisher);
        var restarted = services.GetRequiredService<PersonalDelegation>();
        await restarted.RunAsync(ct).ConfigureAwait(false);
        await restarted.RunAsync(ct).ConfigureAwait(false);
        var restored = await remote.ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, restored.Length);
        Assert.All(restored, row =>
        {
            Assert.Equal(link.PublisherId, row.PeerId);
            Assert.Equal(link.ProviderId, row.ServerId);
            Assert.NotEqual(setup.Device, row.DeviceId);
            Assert.True(row.Provisioned);
            Assert.Contains(waiting, profile => profile.Id == row.OriginId && profile.Protocol == row.Protocol);
        });
        foreach (var original in held)
        {
            var current = Assert.Single(restored, row => row.OriginId == original.OriginId);
            Assert.Equal(original.Id, current.Id);
            Assert.Equal(original.BindingId, current.BindingId);
        }

        var awg = await provider.Clients.ListAsync(ct).ConfigureAwait(false);
        Assert.Single(awg);
        var accounts = await provider.Db.XrayClients.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var xray = Assert.Single(accounts);
        Assert.NotNull(xray.DelegatedDeviceId);
        Assert.Null(xray.PersonalDeviceId);
        var owners = await provider.Db.PersonalOwners.AnyAsync(ct).ConfigureAwait(false);
        var devices = await provider.Db.PersonalDevices.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(owners);
        Assert.False(devices);

        var ready = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, ready.Manifest.Items.Count);
        Assert.Empty(ready.Manifest.Revoked);
        foreach (var item in ready.Manifest.Items)
        {
            Assert.Equal("ready", item.State);
            Assert.NotNull(item.Url);
            var file = await setup.Reader.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(200, file.Status);
            var digest = SubscriptionAnswer.ConfigRevision(file.Body);
            Assert.Equal(item.Revision, digest);
        }

        var ack = await setup.Reader.ConfirmAsync(ready, ct).ConfigureAwait(false);
        Assert.Equal(204, ack.Status);
        link.Disconnected = true;
        var offline = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        CheckPartialIndex(offline.Manifest, link);
        var previous = ready.Manifest.Items.First(item => item.Server == link.ProviderId);
        var unavailable = await setup.Reader.SendAsync(ct, previous.Url).ConfigureAwait(false);
        Assert.Equal(503, unavailable.Status);
        Assert.Empty(unavailable.Body);
    }

    [Fact]
    public async Task PersonalDelegationUpdatesPrioritiesWithoutReplacingAccess()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var first = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var state = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var template = Assert.Single(state.Templates, item => item.Id is null);
        var selection = template.Selection.Select(item =>
            item.ServerId == link.ProviderId ? item with { Priority = item.Protocol == "awg" ? 3 : 2 } : item)
            .ToArray();
        using var scope = publisher.Scopes.CreateScope();
        var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
        var draft = new PanelDraft("template", template.Stamp, Selection: selection);
        var preview = await editor.PreviewAsync(draft, ct).ConfigureAwait(false);
        Assert.Equal(2, preview.Changes.Count);
        Assert.All(preview.Changes, change =>
        {
            Assert.Equal(link.ProviderId, change.ServerId);
            Assert.Equal("update", change.Action);
        });
        var approved = draft with { Confirmation = preview.Confirmation };
        await editor.ApplyAsync(approved, ct).ConfigureAwait(false);
        link.LoseAcknowledgement = true;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var pending = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(pending, row => Assert.Equal(AssignmentAction.Update, row.PendingAction));
        link.LoseAcknowledgement = false;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var changed = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Empty(changed.Manifest.Revoked);
        Assert.True(changed.Manifest.Version > first.Manifest.Version);
        foreach (var old in first.Manifest.Items)
        {
            var current = Assert.Single(changed.Manifest.Items, item => item.Id == old.Id);
            Assert.Equal("ready", current.State);
            Assert.Equal(old.Revision, current.Revision);
            if (old.Server == link.ProviderId)
            {
                Assert.NotEqual(old.Priority, current.Priority);
                Assert.True(current.Generation > old.Generation);
            }
            else
            {
                Assert.Equal(old, current);
            }
        }
    }

    [Fact]
    public async Task PersonalDelegationStopsPublishingBeforeTheRemoteRevocationIsAcknowledged()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var ready = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var remote = ready.Manifest.Items.Where(item => item.Server == link.ProviderId).ToArray();
        Assert.Equal(2, remote.Length);
        Assert.All(remote, item => Assert.Equal("ready", item.State));
        link.Disconnected = true;
        var manager = publisher.Services.GetRequiredService<PersonalAccessManager>();
        var decision = await manager.SetDeviceAsync(setup.Owner, setup.Device, false, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, decision.Outcome);
        await worker.RunAsync(ct).ConfigureAwait(false);
        var revoked = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Empty(revoked.Manifest.Items);
        foreach (var item in remote)
        {
            Assert.Contains(revoked.Manifest.Revoked, row => row.Id == item.Id && row.Generation > item.Generation);
            var file = await setup.Reader.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(404, file.Status);
            Assert.Empty(file.Body);
        }

        var live = provider.Db.Set<DelegatedProfileEntity>().Where(row => row.Provisioned);
        var remaining = await live.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, remaining);
        link.Disconnected = false;
        link.LoseAcknowledgement = true;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var pending = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(pending, row => Assert.Equal(AssignmentAction.Revoke, row.PendingAction));
        var afterLoss = await live.CountAsync(ct).ConfigureAwait(false);
        Assert.True(afterLoss < remaining);
        link.LoseAcknowledgement = false;
        using var services = link.Reopen(publisher);
        var restarted = services.GetRequiredService<PersonalDelegation>();
        await restarted.RunAsync(ct).ConfigureAwait(false);
        var confirmed = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(confirmed, row =>
        {
            Assert.Equal(AssignmentAction.Keep, row.PendingAction);
            Assert.False(row.Allowed);
            Assert.False(row.Provisioned);
            Assert.Null(row.BindingId);
        });
        var awg = await provider.Clients.ListAsync(ct).ConfigureAwait(false);
        var xray = await provider.Db.XrayClients.AnyAsync(ct).ConfigureAwait(false);
        Assert.Empty(awg);
        Assert.False(xray);

        await manager.SetDeviceAsync(setup.Owner, setup.Device, true, ct).ConfigureAwait(false);
        await restarted.RunAsync(ct).ConfigureAwait(false);
        var restored = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        foreach (var original in remote)
        {
            var renewed = Assert.Single(restored.Manifest.Items, item => item.Id == original.Id);
            Assert.Equal("ready", renewed.State);
            Assert.True(renewed.Generation > original.Generation);
            Assert.NotEqual(original.Revision, renewed.Revision);
        }
    }

    private static async Task<(Reader Reader, Guid Owner, Guid Device)> PrepareDelegationAsync(
        Bench publisher,
        Bench provider,
        DelegationLink link,
        CancellationToken ct)
    {
        await ConfigureAsync(publisher, ct).ConfigureAwait(false);
        await ConfigureAsync(provider, ct).ConfigureAwait(false);
        await link.ConnectAsync(publisher, provider, ct).ConfigureAwait(false);
        await GrantInterfacesAsync(provider, link.PublisherId, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var state = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var template = Assert.Single(state.Templates, item => item.Id is null);
        var remote = state.Interfaces.Where(item => item.ServerId == link.ProviderId && item.Available).ToArray();
        Assert.Equal(2, remote.Length);
        var entries = remote.Select(item =>
        {
            var priority = item.Protocol == "awg" ? 2 : 3;
            return new PanelSelection(item.ServerId, item.Protocol, item.InterfaceId, priority);
        });
        var selection = template.Selection.Concat(entries).ToArray();
        var draft = new PanelDraft("template", template.Stamp, Selection: selection);
        using var scope = publisher.Scopes.CreateScope();
        var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
        var preview = await editor.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = preview.Confirmation };
        await editor.ApplyAsync(confirmed, ct).ConfigureAwait(false);

        var owner = await CreateAsync(publisher, 1, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(publisher, owner, "federated-phone", ct).ConfigureAwait(false);
        var pending = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var device = pending.Manifest.Device;
        var manager = publisher.Services.GetRequiredService<PersonalAccessManager>();
        var admission = await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, admission.Outcome);
        return (reader, owner.Id, device);
    }

    private static async Task<PanelInterface[]> GrantInterfacesAsync(
        Bench provider,
        Guid publisherId,
        CancellationToken ct,
        bool awgOnly = false)
    {
        using var scope = provider.Scopes.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<InterfaceGrants>();
        var view = await access.ReadAsync(publisherId, ct).ConfigureAwait(false);
        Assert.NotNull(view);
        Assert.True(view.CanGrant);
        Assert.Empty(view.Selected);
        var permitted = view.Interfaces.Where(item => !awgOnly || item.Protocol == "awg")
            .Select(item => new PanelTarget(item.ServerId, item.Protocol, item.InterfaceId)).ToArray();
        var edit = new GrantEdit(view.PairedAt, view.Revision, permitted);
        await access.SaveAsync(publisherId, edit, ct).ConfigureAwait(false);
        return view.Interfaces;
    }

    private static async Task<PersonalPanelState> DelegationPanelAsync(Bench publisher, CancellationToken ct)
    {
        using var scope = publisher.Scopes.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<PersonalPanelReader>();
        return await reader.ListAsync("publisher.example.test", ct).ConfigureAwait(false);
    }

    private static async Task<PersonalProfileEntity[]> ForeignAssignmentsAsync(
        Bench publisher,
        Guid provider,
        CancellationToken ct)
    {
        var assignments = await publisher.Db.PersonalProfiles.AsNoTracking().Where(row => row.ServerId == provider)
            .ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, assignments.Length);
        return assignments;
    }

    private static void CheckPartialIndex(PersonalManifest manifest, DelegationLink link)
    {
        Assert.Equal(4, manifest.Items.Count);
        Assert.Empty(manifest.Revoked);
        foreach (var item in manifest.Items)
        {
            if (item.Server == link.PublisherId)
            {
                Assert.Equal("ready", item.State);
            }
            else
            {
                Assert.Equal(link.ProviderId, item.Server);
                Assert.Equal("pending", item.State);
                Assert.Null(item.Url);
            }
        }
    }
}
