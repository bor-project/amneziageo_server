using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Theory]
    [InlineData("owner", 100_000_000L, 80_000_000L)]
    [InlineData("device", 60_000_000L, 40_000_000L)]
    public async Task ReapprovalKeepsRemoteRatesAndQuotaUntilRevocationIsAcknowledged(
        string scope,
        long upload,
        long download)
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
        var subject = scope == "owner" ? setup.Owner : setup.Device;
        var limits = new TrafficLimits(true, upload, download, quota, "month", reducedUpload, reducedDownload);
        var edit = new TrafficEdit(scope, subject, "0", limits);
        var db = publisher.Db;
        await TrafficPanel.SaveAsync(setup.Owner, edit, db, publisher.Clock, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();

        var local = publisher.Services.GetRequiredService<PersonalTrafficWorker>();
        var remote = provider.Services.GetRequiredService<PersonalTrafficWorker>();
        await local.CollectAsync(ct).ConfigureAwait(false);
        var requests = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
        Assert.Equal(2, requests.Length);
        await ExchangeAsync().ConfigureAwait(false);
        await remote.CollectAsync(ct).ConfigureAwait(false);
        await ExchangeAsync().ConfigureAwait(false);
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
        var on = await access.SetDeviceAsync(setup.Owner, setup.Device, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, on.Outcome);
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
        await local.CollectAsync(ct).ConfigureAwait(false);
        await CheckSharesAsync(publisher, 2).ConfigureAwait(false);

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
                var profile = item.Profile;
                var protocol = PanelTarget.Code(profile.Protocol);
                var request = new DelegationRequest(
                    "traffic", profile.Id, profile.Generation, protocol, profile.InterfaceId, profile.RemoteGrantId)
                {
                    Traffic = item.Pull
                };
                var response = await exchange.SendAsync(profile.ServerId, request, ct).ConfigureAwait(false);
                Assert.NotNull(response?.Traffic);
                await TrafficTransfer.ImportAsync(source, setup.Owner, profile, response.Traffic, now, ct)
                    .ConfigureAwait(false);
            }
        }

        async Task CheckSharesAsync(Bench node, int shares)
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
                Assert.Equal(bytes, slice.Ceiling);
                Assert.Equal(slowUp, slice.Exhausted.Upload);
                Assert.Equal(slowDown, slice.Exhausted.Download);
            }
        }
    }
}
