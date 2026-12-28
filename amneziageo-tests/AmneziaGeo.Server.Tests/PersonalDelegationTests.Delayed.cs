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
    public async Task PersonalDelegationHonorsRevocationDeliveredBeforeTheFirstCreate()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        await ConfigureAsync(provider, ct).ConfigureAwait(false);
        await link.ConnectAsync(publisher, provider, ct).ConfigureAwait(false);
        await GrantInterfacesAsync(provider, link.PublisherId, ct).ConfigureAwait(false);
        var exchange = publisher.Services.GetRequiredService<IPersonalExchange>();
        var discovery = new DelegationRequest("catalog");
        var catalog = await exchange.SendAsync(link.ProviderId, discovery, ct).ConfigureAwait(false);
        Assert.NotNull(catalog?.Interfaces);
        Assert.Equal(2, catalog.Interfaces.Length);
        var delayed = new List<DelegationRequest>();
        foreach (var target in catalog.Interfaces)
        {
            var id = Guid.NewGuid();
            var create = new DelegationRequest("create", id, 1, target.Protocol, target.InterfaceId, target.Grant);
            delayed.Add(create);
            var revoke = create with { Action = "revoke", Generation = 2 };
            var accepted = await exchange.SendAsync(link.ProviderId, revoke, ct).ConfigureAwait(false);
            Assert.Equal("ok", accepted?.Status);
        }

        var elapsed = TimeSpan.FromDays(30);
        publisher.Clock.Pass(elapsed);
        provider.Clock.Pass(elapsed);
        var current = await exchange.SendAsync(link.ProviderId, discovery, ct).ConfigureAwait(false);
        Assert.NotNull(current?.Interfaces);
        Assert.Equal(catalog.Interfaces, current.Interfaces);
        foreach (var create in delayed)
        {
            var stale = await exchange.SendAsync(link.ProviderId, create, ct).ConfigureAwait(false);
            Assert.Null(stale);
            var collision = create with { Generation = 2 };
            var denied = await exchange.SendAsync(link.ProviderId, collision, ct).ConfigureAwait(false);
            Assert.Null(denied);
        }

        var ledger = await provider.Db.Set<DelegatedProfileEntity>().AsNoTracking().ToArrayAsync(ct)
            .ConfigureAwait(false);
        Assert.Equal(2, ledger.Length);
        Assert.All(ledger, entry =>
        {
            Assert.Equal(2, entry.Generation);
            Assert.False(entry.Allowed);
            Assert.False(entry.Provisioned);
            Assert.Null(entry.BindingId);
        });
        var awg = await provider.Clients.ListAsync(ct).ConfigureAwait(false);
        var xray = await provider.Db.XrayClients.AnyAsync(ct).ConfigureAwait(false);
        Assert.Empty(awg);
        Assert.False(xray);
    }

    [Fact]
    public async Task PersonalDelegationIgnoresCreateReceiptAfterDeviceRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        var manager = publisher.Services.GetRequiredService<PersonalAccessManager>();
        var delivered = default(DelegationRequest);
        var revoked = false;
        link.AfterDelivery = RevokeAsync;
        await worker.RunAsync(ct).ConfigureAwait(false);
        Assert.NotNull(delivered);
        Assert.True(revoked);
        var pending = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        var original = Assert.Single(pending, row => row.Id == delivered.Profile);
        Assert.True(original.Generation > delivered.Generation);
        Assert.False(original.Allowed);
        Assert.False(original.Provisioned);
        Assert.Equal(AssignmentAction.Revoke, original.PendingAction);
        var profiles = provider.Db.Set<DelegatedProfileEntity>().AsNoTracking();
        var remote = await profiles.SingleAsync(row => row.OriginId == original.Id, ct).ConfigureAwait(false);
        Assert.True(remote.Provisioned);
        var result = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Empty(result.Manifest.Items);
        Assert.Contains(result.Manifest.Revoked, row => row.Id == original.Id && row.Generation == original.Generation);

        link.AfterDelivery = null;
        link.Disconnected = false;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var elapsed = TimeSpan.FromDays(30);
        publisher.Clock.Pass(elapsed);
        provider.Clock.Pass(elapsed);
        var exchange = publisher.Services.GetRequiredService<IPersonalExchange>();
        var discovery = new DelegationRequest("catalog");
        var current = await exchange.SendAsync(link.ProviderId, discovery, ct).ConfigureAwait(false);
        Assert.NotNull(current?.Interfaces);
        Assert.Contains(current.Interfaces, item => item.Grant == delivered.Grant);
        var replay = await exchange.SendAsync(link.ProviderId, delivered, ct).ConfigureAwait(false);
        Assert.Null(replay);
        var retired = await profiles.SingleAsync(row => row.OriginId == original.Id, ct).ConfigureAwait(false);
        Assert.Equal(original.Generation, retired.Generation);
        Assert.False(retired.Provisioned);
        Assert.False(retired.Allowed);
        Assert.Null(retired.BindingId);

        async Task RevokeAsync(DelegationRequest request)
        {
            if (request.Action != "create" || Interlocked.CompareExchange(ref delivered, request, null) is not null)
            {
                return;
            }

            link.Disconnected = true;
            var decision = await manager.SetDeviceAsync(setup.Owner, setup.Device, false, ct).ConfigureAwait(false);
            revoked = decision.Outcome == AccessOutcome.Accepted;
        }
    }
}
