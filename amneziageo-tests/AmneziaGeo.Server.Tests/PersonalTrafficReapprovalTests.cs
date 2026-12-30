using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Api.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Theory]
    [InlineData("owner", 100_000_000L, 80_000_000L, false)]
    [InlineData("device", 60_000_000L, 40_000_000L, false)]
    [InlineData("owner", 100_000_000L, 80_000_000L, true)]
    public async Task ReapprovalKeepsRemoteRatesAndQuotaUntilRevocationIsAcknowledged(
        string scope,
        long upload,
        long download,
        bool recreateBeforeCollection)
    {
        const long quota = 8 * GiB;
        const long reducedUpload = 8_000_000;
        const long reducedDownload = 4_000_000;
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        var now = DateTimeOffset.UtcNow;
        using var publisher = new Bench(now: now, configure: Register);
        using var provider = new Bench(now: now, configure: Register);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var delegation = publisher.Services.GetRequiredService<PersonalDelegation>();
        await delegation.RunAsync(ct).ConfigureAwait(false);
        if (!recreateBeforeCollection)
        {
            var unrestricted = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
            Assert.Equal(4, unrestricted.Manifest.Items.Count);
            Assert.All(unrestricted.Manifest.Items, Ready);
        }
        var subject = scope == "owner" ? setup.Owner : setup.Device;
        var limits = new TrafficLimits(true, upload, download, quota, "month", reducedUpload, reducedDownload);
        var edit = new TrafficEdit(scope, subject, "0", limits);
        var db = publisher.Db;
        await TrafficPanel.SaveAsync(setup.Owner, edit, db, publisher.Clock, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();

        var firstIndex = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, firstIndex.Manifest.Items.Count);
        Assert.All(firstIndex.Manifest.Items, Pending);

        var local = publisher.Services.GetRequiredService<PersonalTrafficWorker>();
        var remote = provider.Services.GetRequiredService<PersonalTrafficWorker>();
        await local.CollectAsync(ct).ConfigureAwait(false);
        var requests = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
        Assert.Equal(2, requests.Length);
        await ExchangeAsync().ConfigureAwait(false);
        await remote.CollectAsync(ct).ConfigureAwait(false);
        await ExchangeAsync().ConfigureAwait(false);
        var active = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, active.Manifest.Items.Count);
        Assert.All(active.Manifest.Items, Ready);
        var grants = await db.Set<TrafficGrantEntity>().AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, grants.Length);
        Assert.All(grants, grant =>
        {
            Assert.True(grant.Sequence > 0);
            Assert.Equal(grant.Sequence, grant.Acknowledged);
            Assert.Equal(grant.Command, grant.Confirmed);
        });
        await CheckSharesAsync(publisher, 4).ConfigureAwait(false);
        await CheckSharesAsync(provider, 4).ConfigureAwait(false);

        link.Disconnected = true;
        var access = publisher.Services.GetRequiredService<PersonalAccessManager>();
        var off = await access.SetDeviceAsync(setup.Owner, setup.Device, false, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, off.Outcome);
        await delegation.RunAsync(ct).ConfigureAwait(false);
        if (!recreateBeforeCollection)
        {
            await local.CollectAsync(ct).ConfigureAwait(false);
        }
        var on = await access.SetDeviceAsync(setup.Owner, setup.Device, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, on.Outcome);
        var newlyActive = await TrafficLimitSnapshot.ReadAsync(publisher.Db, now, ct).ConfigureAwait(false);
        CheckSuspended(newlyActive);
        var waitingLocal = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var localItems = waitingLocal.Manifest.Items.Where(item => item.Server == link.PublisherId).ToArray();
        Assert.Equal(2, localItems.Length);
        Assert.All(localItems, Pending);
        await delegation.RunAsync(ct).ConfigureAwait(false);
        var waiting = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(waiting, profile =>
        {
            Assert.True(profile.Allowed);
            Assert.True(profile.Retiring);
            Assert.False(profile.Provisioned);
            Assert.NotNull(profile.RemoteGrantId);
            Assert.Equal(AssignmentAction.Create, profile.PendingAction);
        });
        await local.CollectAsync(ct).ConfigureAwait(false);
        await CheckSharesAsync(provider, 4).ConfigureAwait(false);
        await CheckSharesAsync(publisher, 4).ConfigureAwait(false);
        if (recreateBeforeCollection)
        {
            var resumed = await TrafficLimitSnapshot.ReadAsync(publisher.Db, now, ct).ConfigureAwait(false);
            foreach (var (_, account, command) in resumed.Selected)
            {
                var original = Assert.Single(grants, g => g.ProfileId == account.Id);
                Assert.Equal(original.Sequence, command.Sequence);
                Assert.Equal(original.Sequence, account.Applied);
            }
        }

        link.Disconnected = false;
        link.LoseAcknowledgement = true;
        await delegation.RunAsync(ct).ConfigureAwait(false);
        var lost = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(lost, profile => Assert.True(profile.Retiring));
        var remaining = await MeterBindings.ListAsync(provider.Db, ct).ConfigureAwait(false);
        Assert.Empty(remaining);
        await local.CollectAsync(ct).ConfigureAwait(false);
        await CheckSharesAsync(publisher, 4).ConfigureAwait(false);

        link.LoseAcknowledgement = false;
        await delegation.RunAsync(ct).ConfigureAwait(false);
        var released = await ForeignAssignmentsAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        Assert.All(released, profile =>
        {
            Assert.False(profile.Retiring);
            Assert.False(profile.Provisioned);
            Assert.Null(profile.RemoteGrantId);
            Assert.Null(profile.BindingId);
        });
        if (!recreateBeforeCollection)
        {
            await local.CollectAsync(ct).ConfigureAwait(false);
            await CheckSharesAsync(publisher, 2).ConfigureAwait(false);
        }

        await delegation.RunAsync(ct).ConfigureAwait(false);
        await remote.CollectAsync(ct).ConfigureAwait(false);
        var early = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
        if (recreateBeforeCollection)
        {
            Assert.Equal(2, early.Length);
            var prior = requests[0];
            var renewed = Assert.Single(early, item => item.Profile.Id == prior.Profile.Id);
            Assert.True(renewed.Profile.Generation > prior.Profile.Generation);
            Assert.Equal(prior.Pull.Command.Sequence, renewed.Pull.Command.Sequence);
            using var retryScope = publisher.Scopes.CreateScope();
            var sender = retryScope.ServiceProvider.GetRequiredService<IPersonalExchange>();
            var stale = await RequestAsync(sender, prior).ConfigureAwait(false);
            Assert.Null(stale);
            var forged = renewed.Pull.Command with { Slices = [] };
            var pull = renewed.Pull with { Command = forged };
            var changed = renewed with { Pull = pull };
            var conflict = await RequestAsync(sender, changed).ConfigureAwait(false);
            Assert.Null(conflict);
        }
        else
        {
            Assert.Empty(early);
        }
        var suspended = await TrafficLimitSnapshot.ReadAsync(provider.Db, now, ct).ConfigureAwait(false);
        CheckSuspended(suspended);
        var waitingRemote = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var remoteItems = waitingRemote.Manifest.Items.Where(item => item.Server == link.ProviderId).ToArray();
        Assert.Equal(2, remoteItems.Length);
        Assert.All(remoteItems, Pending);

        for (var round = 0; round < 3; round++)
        {
            await local.CollectAsync(ct).ConfigureAwait(false);
            await CheckSharesAsync(publisher, 4, equalQuota: false).ConfigureAwait(false);
            requests = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
            Assert.Equal(2, requests.Length);
            await ExchangeAsync().ConfigureAwait(false);
            await remote.CollectAsync(ct).ConfigureAwait(false);
            await ExchangeAsync().ConfigureAwait(false);
            var here = await TrafficLimitSnapshot.ReadAsync(publisher.Db, now, ct).ConfigureAwait(false);
            var there = await TrafficLimitSnapshot.ReadAsync(provider.Db, now, ct).ConfigureAwait(false);
            var reserved = here.Selected.Concat(there.Selected).SelectMany(row => row.Command.Slices)
                .Sum(slice => slice.Ceiling ?? 0);
            Assert.InRange(reserved, 0, quota);
            if (round == 2)
            {
                Assert.Equal(quota, reserved);
            }
        }
        await CheckSharesAsync(provider, 4, equalQuota: false).ConfigureAwait(false);
        var available = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, available.Manifest.Items.Count);
        Assert.All(available.Manifest.Items, Ready);
        if (!recreateBeforeCollection && scope == "owner")
        {
            await CheckDisabledLimitsAsync().ConfigureAwait(false);
        }

        async Task CheckDisabledLimitsAsync()
        {
            await access.SetDeviceAsync(setup.Owner, setup.Device, false, ct).ConfigureAwait(false);
            await delegation.RunAsync(ct).ConfigureAwait(false);
            await local.CollectAsync(ct).ConfigureAwait(false);
            var disabled = new TrafficLimits();
            var update = new TrafficEdit(scope, subject, "1", disabled);
            await TrafficPanel.SaveAsync(setup.Owner, update, db, publisher.Clock, ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            await access.SetDeviceAsync(setup.Owner, setup.Device, true, ct).ConfigureAwait(false);
            await delegation.RunAsync(ct).ConfigureAwait(false);
            await TrafficCoordinator.PrepareAsync(db, now, ct).ConfigureAwait(false);
            requests = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
            Assert.Equal(2, requests.Length);
            Assert.All(requests, item => Assert.Empty(item.Pull.Command.Slices));
            await ExchangeAsync().ConfigureAwait(false);
            var unconfirmed = await TrafficLimitSnapshot.ReadAsync(db, now, ct).ConfigureAwait(false);
            Assert.Equal(2, unconfirmed.Selected.Count);
            Assert.All(unconfirmed.Selected, item =>
            {
                Assert.Equal(0, item.Account.Applied);
                Assert.Empty(item.Command.Slices);
            });
            var afterRemoval = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
            Assert.Equal(4, afterRemoval.Manifest.Items.Count);
            Assert.All(afterRemoval.Manifest.Items, Ready);
        }

        static void Ready(PersonalItem item)
        {
            Assert.Equal("ready", item.State);
            Assert.NotNull(item.Url);
        }

        static void Pending(PersonalItem item)
        {
            Assert.Equal("pending", item.State);
            Assert.Null(item.Url);
        }

        static void CheckSuspended(TrafficLimitSnapshot snapshot)
        {
            var awg = Assert.Single(snapshot.Awg);
            var xray = Assert.Single(snapshot.Xray);
            Assert.True(awg.Value.Blocked);
            Assert.True(xray.Value.Blocked);
            Assert.Empty(snapshot.Selected);
        }

        void Register(IServiceCollection services)
        {
            link.Configure(services);
            services.AddSingleton<ClientMeter>();
            services.AddScoped<PersonalTrafficMeters>();
            services.AddSingleton<IXrayTrafficLimits>(service => service.GetRequiredService<NativeXrayRuntime>());
            services.AddSingleton<PersonalTrafficWorker>();
        }

        async Task ExchangeAsync()
        {
            using var exchangeScope = publisher.Scopes.CreateScope();
            var exchange = exchangeScope.ServiceProvider.GetRequiredService<IPersonalExchange>();
            var source = exchangeScope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var item in requests)
            {
                var report = await RequestAsync(exchange, item).ConfigureAwait(false);
                Assert.NotNull(report);
                await TrafficTransfer.ImportAsync(source, setup.Owner, item.Profile, report, now, ct)
                    .ConfigureAwait(false);
            }
        }

        async Task<TrafficReport?> RequestAsync(IPersonalExchange exchange, PeerWork item)
        {
            var profile = item.Profile;
            var protocol = PanelTarget.Code(profile.Protocol);
            var request = new DelegationRequest(
                "traffic", profile.Id, profile.Generation, protocol, profile.InterfaceId, profile.RemoteGrantId)
            {
                Traffic = item.Pull
            };
            var response = await exchange.SendAsync(profile.ServerId, request, ct).ConfigureAwait(false);
            return response?.Traffic;
        }

        async Task CheckSharesAsync(
            Bench node,
            int shares,
            bool equalQuota = true)
        {
            var snapshot = await TrafficLimitSnapshot.ReadAsync(node.Db, now, ct).ConfigureAwait(false);
            Assert.Single(snapshot.Awg);
            Assert.Single(snapshot.Xray);
            Assert.Equal(2, snapshot.Selected.Count);
            var up = upload / shares;
            var down = download / shares;
            var bytes = quota / shares;
            var slowUp = reducedUpload / shares;
            var slowDown = reducedDownload / shares;
            foreach (var (_, account, command) in snapshot.Selected)
            {
                Assert.Equal(command.Sequence, account.Applied);
                Assert.Empty(account.Error);
                var slice = Assert.Single(command.Slices);
                Assert.Equal(scope, slice.Scope);
                Assert.Equal(up, slice.Normal.Upload);
                Assert.Equal(down, slice.Normal.Download);
                if (equalQuota)
                {
                    Assert.Equal(bytes, slice.Ceiling);
                }
                else
                {
                    Assert.True(slice.Ceiling > 0);
                }
                Assert.Equal(slowUp, slice.Exhausted.Upload);
                Assert.Equal(slowDown, slice.Exhausted.Download);
            }
        }
    }
}
