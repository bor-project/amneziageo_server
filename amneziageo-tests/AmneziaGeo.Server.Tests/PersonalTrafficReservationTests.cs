using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalTrafficReservationWaitsForSignedConfirmationAfterPublisherRestart()
    {
        const long quota = 10 * GiB;
        const long half = 5 * GiB;
        const long xrayUsage = 2 * GiB;
        const long used = half + xrayUsage;
        const long remaining = quota - used;
        const long reduced = 3 * GiB;
        const long raised = 7 * GiB;
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        await SelectRemoteOnlyAsync(publisher, link.ProviderId, ct).ConfigureAwait(false);
        var index = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, index.Manifest.Items.Count);
        Assert.All(index.Manifest.Items, item => Assert.Equal(link.ProviderId, item.Server));
        var device = new TrafficDevice(setup.Reader, index);
        var now = publisher.Clock.Now;
        var limits = new TrafficLimits(true, 100_000_000, 100_000_000, quota, "month", QuotaAction: "block");
        var edit = new TrafficEdit("owner", setup.Owner, "0", limits);
        await TrafficPanel.SaveAsync(setup.Owner, edit, publisher.Db, publisher.Clock, ct).ConfigureAwait(false);
        var remote = await provider.Db.Set<DelegatedProfileEntity>().AsNoTracking()
            .ToDictionaryAsync(row => row.OriginId, ct).ConfigureAwait(false);
        var services = publisher.Services;
        var initial = await AllocateAsync(services).ConfigureAwait(false);
        Check(initial.Awg, 1, half);
        Check(initial.Xray, 1, half);
        await InstallAsync(services, initial.Awg).ConfigureAwait(false);
        await InstallAsync(services, initial.Xray).ConfigureAwait(false);
        var awg = Sample(initial.Awg, half, 0);
        var xray = Sample(initial.Xray, 0, xrayUsage);
        PersonalMeterReading[] readings = [awg, xray];
        await TrafficCollection.RecordAsync(provider.Db, readings, ct).ConfigureAwait(false);
        await ConfirmAsync(services, initial.Awg).ConfigureAwait(false);
        await ConfirmAsync(services, initial.Xray).ConfigureAwait(false);

        var reclaim = await AllocateAsync(services).ConfigureAwait(false);
        Check(reclaim.Awg, 1, half);
        Check(reclaim.Xray, 2, reduced);
        await InstallAsync(services, reclaim.Xray).ConfigureAwait(false);
        var deliveries = new List<DelegationRequest>();
        link.AfterDelivery = request =>
        {
            deliveries.Add(request);
            return Task.CompletedTask;
        };
        link.LoseAcknowledgement = true;
        var lost = await DeliverAsync(services, reclaim.Xray).ConfigureAwait(false);
        link.LoseAcknowledgement = false;
        link.AfterDelivery = null;
        Assert.Null(lost);
        var delivered = Assert.Single(deliveries);
        Assert.Equal(reclaim.Xray.Profile.Id, delivered.Profile);
        Assert.Equal(2, delivered.Traffic?.Command.Sequence);

        using var reopened = link.Reopen(publisher);
        var retry = await AllocateAsync(reopened).ConfigureAwait(false);
        var pending = await publisher.Db.Set<TrafficGrantEntity>().AsNoTracking()
            .SingleAsync(row => row.ProfileId == retry.Xray.Profile.Id, ct).ConfigureAwait(false);
        var reserved = initial.Xray.Pull.Command.Encode();
        Assert.Equal(1, pending.Acknowledged);
        Assert.Equal(reserved, pending.Confirmed);
        Check(retry.Awg, 1, half);
        Check(retry.Xray, 2, reduced);
        var original = reclaim.Xray.Pull.Command.Encode();
        var repeated = retry.Xray.Pull.Command.Encode();
        Assert.Equal(original, repeated);
        await ConfirmAsync(reopened, retry.Xray).ConfigureAwait(false);
        var released = await AllocateAsync(reopened).ConfigureAwait(false);
        Check(released.Awg, 2, raised);
        Check(released.Xray, 2, reduced);
        await InstallAsync(reopened, released.Awg).ConfigureAwait(false);
        await ConfirmAsync(reopened, released.Awg).ConfigureAwait(false);
        await ConfirmAsync(reopened, retry.Xray).ConfigureAwait(false);
        var stale = await DeliverAsync(reopened, initial.Xray).ConfigureAwait(false);
        Assert.Null(stale);
        var final = await AllocateAsync(reopened).ConfigureAwait(false);
        Check(final.Awg, 2, raised);
        Check(final.Xray, 2, reduced);
        var usage = await ReadUsageAsync(publisher, device, ct).ConfigureAwait(false);
        Assert.True(usage.Complete);
        Assert.Equal(half, usage.Total.Upload);
        Assert.Equal(xrayUsage, usage.Total.Download);
        Assert.Equal(usage.Total, usage.Current);
        var history = await TrafficHistory.ReadAsync(publisher.Db, setup.Owner, now, ct).ConfigureAwait(false);
        var subject = new TrafficSubject("owner", setup.Owner);
        var window = history.Window(subject, history.Targets);
        Assert.Equal(used, window.Used);
        Assert.Equal(remaining, window.Remaining);

        async Task<(PeerWork Awg, PeerWork Xray)> AllocateAsync(IServiceProvider source)
        {
            using var scope = source.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await TrafficCoordinator.PrepareAsync(db, now, ct).ConfigureAwait(false);
            var requests = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
            Assert.Equal(2, requests.Length);
            var first = Assert.Single(requests, row => row.Profile.Protocol == AccessProtocol.Awg);
            var second = Assert.Single(requests, row => row.Profile.Protocol == AccessProtocol.Xray);
            return (first, second);
        }

        PersonalMeterReading Sample(PeerWork item, long upload, long download)
        {
            var assignment = remote[item.Profile.Id];
            Assert.NotNull(assignment.BindingId);
            return new PersonalMeterReading(
                assignment.Id, assignment.DeviceId, assignment.PeerId, assignment.OriginId,
                assignment.Generation, assignment.BindingId, upload, download, now);
        }

        async Task InstallAsync(IServiceProvider source, PeerWork item)
        {
            var pending = await DeliverAsync(source, item).ConfigureAwait(false);
            Assert.NotNull(pending);
            using var scope = provider.Scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var id = remote[item.Profile.Id].Id;
            var account = await db.Set<ProfileTrafficEntity>().SingleAsync(a => a.Id == id, ct).ConfigureAwait(false);
            var plan = item.Pull.Command.Encode();
            Assert.Equal(plan, account.Plan);
            Assert.Equal(account.Applied, pending.Applied);
            Assert.True(pending.Applied < item.Pull.Command.Sequence);
            account.Applied = item.Pull.Command.Sequence;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        async Task ConfirmAsync(IServiceProvider source, PeerWork item)
        {
            var reply = await DeliverAsync(source, item).ConfigureAwait(false);
            Assert.NotNull(reply);
            Assert.Equal(item.Pull.Command.Sequence, reply.Applied);
            Assert.Empty(reply.Error);
            Assert.Single(reply.Days);
        }

        async Task<TrafficReport?> DeliverAsync(IServiceProvider source, PeerWork item)
        {
            using var scope = source.CreateScope();
            var exchange = scope.ServiceProvider.GetRequiredService<IPersonalExchange>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var profile = item.Profile;
            var code = PanelTarget.Code(profile.Protocol);
            var request = new DelegationRequest(
                "traffic", profile.Id, profile.Generation, code, profile.InterfaceId, profile.RemoteGrantId)
            {
                Traffic = item.Pull
            };
            var response = await exchange.SendAsync(profile.ServerId, request, ct).ConfigureAwait(false);
            if (response is null)
            {
                return null;
            }
            Assert.Equal("ok", response.Status);
            Assert.NotNull(response.Traffic);
            await TrafficTransfer.ImportAsync(db, setup.Owner, profile, response.Traffic, now, ct).ConfigureAwait(false);
            return response.Traffic;
        }

        static void Check(PeerWork item, long sequence, long ceiling)
        {
            var command = item.Pull.Command;
            Assert.Equal(sequence, command.Sequence);
            var slice = Assert.Single(command.Slices);
            Assert.Equal("owner", slice.Scope);
            Assert.Equal(ceiling, slice.Ceiling);
            Assert.Equal(50_000_000, slice.Normal.Upload);
            Assert.Equal(50_000_000, slice.Normal.Download);
            Assert.True(slice.Exhausted.Blocked);
        }
    }

    private static async Task SelectRemoteOnlyAsync(
        Bench publisher,
        Guid provider,
        CancellationToken ct)
    {
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var state = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var template = Assert.Single(state.Templates, item => item.Id is null);
        var selection = template.Selection.Where(item => item.ServerId == provider)
            .Select(item => item with { Priority = item.Protocol == "awg" ? 0 : 1 }).ToArray();
        using var scope = publisher.Scopes.CreateScope();
        var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
        var draft = new PanelDraft("template", template.Stamp, Selection: selection);
        var preview = await editor.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = preview.Confirmation };
        await editor.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        await worker.RunAsync(ct).ConfigureAwait(false);
    }
}
