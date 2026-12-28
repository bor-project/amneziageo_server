using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalDelegationNewPairCannotAcknowledgeOldAccessUntilCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var work = publisher.Services.GetRequiredService<PersonalDelegation>();
        await work.RunAsync(ct).ConfigureAwait(false);
        var old = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(old, item => Assert.True(item.Provisioned));
        var manager = publisher.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(setup.Owner, setup.Device, false, ct).ConfigureAwait(false);
        var service = provider.Services.GetRequiredService<FederationStore>();
        var issuer = publisher.Services.GetRequiredService<FederationStore>();
        var unlinked = await issuer.RevokePeerAsync(link.ProviderId, ct).ConfigureAwait(false);
        Assert.True(unlinked);
        var forgotten = await service.RevokePeerAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.True(forgotten);
        await link.ConnectAsync(publisher, provider, ct).ConfigureAwait(false);
        var rights = provider.Services.GetRequiredService<InterfaceGrants>();
        var view = await rights.ReadAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.NotNull(view);
        Assert.Empty(view.Selected);

        await work.RunAsync(ct).ConfigureAwait(false);
        var waiting = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(waiting, row => Assert.Equal(AssignmentAction.Revoke, row.PendingAction));
        var records = provider.Db.Set<DelegatedProfileEntity>().AsNoTracking();
        var outstanding = await records.CountAsync(row => row.Provisioned, ct).ConfigureAwait(false);
        Assert.Equal(2, outstanding);

        var cleaner = provider.Services.GetRequiredService<PersonalDelegation>();
        await cleaner.RunAsync(ct).ConfigureAwait(false);
        var issued = await records.AnyAsync(row => row.Allowed || row.Provisioned || row.Retiring, ct).ConfigureAwait(false);
        Assert.False(issued);
        await work.RunAsync(ct).ConfigureAwait(false);
        var retired = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(retired, row => Assert.Equal(AssignmentAction.Keep, row.PendingAction));
    }

    [Fact]
    public async Task PersonalDelegationClosingTheSendDirectionRetiresGrantsUntilExplicitApproval()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var service = provider.Services.GetRequiredService<FederationStore>();
        var peer = await service.FindExchangeAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.NotNull(peer?.Credentials);
        var linkId = peer.Credentials.LinkId;
        var previous = Assert.Single(peer.Policy.Roles);
        var off = previous with { SendCatalog = false, PublishToClients = false };
        var policy = peer.Policy with { Roles = [off] };
        var closed = await service.SetPeerPolicyAsync(link.PublisherId, linkId, policy, ct).ConfigureAwait(false);
        Assert.True(closed);
        var cleaner = provider.Services.GetRequiredService<PersonalDelegation>();
        await cleaner.RunAsync(ct).ConfigureAwait(false);
        var issued = await provider.Db.Set<DelegatedProfileEntity>().AnyAsync(p => p.Provisioned, ct)
            .ConfigureAwait(false);
        Assert.False(issued);
        var remaining = await provider.Db.Set<InterfaceGrantEntity>().AnyAsync(ct).ConfigureAwait(false);
        Assert.False(remaining);
        var paused = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        CheckPartialIndex(paused.Manifest, link);

        var state = await service.FindExchangeAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.NotNull(state);
        var restore = peer.Policy with { Revision = state.Policy.Revision };
        var enabled = await service.SetPeerPolicyAsync(link.PublisherId, linkId, restore, ct).ConfigureAwait(false);
        Assert.True(enabled);
        await worker.RunAsync(ct).ConfigureAwait(false);
        var held = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, held.Manifest.Revoked.Count);
        await GrantInterfacesAsync(provider, link.PublisherId, ct).ConfigureAwait(false);
        await worker.RunAsync(ct).ConfigureAwait(false);
        var active = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, active.Manifest.Items.Count);
        Assert.All(active.Manifest.Items, item => Assert.Equal("ready", item.State));
    }

    [Fact]
    public async Task PersonalDelegationDiscardedFileResponseCannotEscapeAfterRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var active = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var profile = active.Manifest.Items.First(item => item.Server == link.ProviderId);
        Assert.NotNull(profile.Url);
        var manager = publisher.Services.GetRequiredService<PersonalAccessManager>();
        var fired = false;
        link.AfterDelivery = async request =>
        {
            if (request.Action == "file")
            {
                var decision = await manager.SetDeviceAsync(setup.Owner, setup.Device, false, ct).ConfigureAwait(false);
                fired = decision.Outcome == AccessOutcome.Accepted;
            }
        };
        var file = await setup.Reader.SendAsync(ct, profile.Url).ConfigureAwait(false);
        Assert.True(fired);
        Assert.Equal(404, file.Status);
        Assert.Empty(file.Body);
    }
}
