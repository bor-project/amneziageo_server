using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalTrafficRecoversLostReportsAndRejectsAnUnrelatedGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var now = publisher.Clock.Now;
        var db = publisher.Db;
        await TrafficCoordinator.PrepareAsync(db, now, ct).ConfigureAwait(false);
        var requests = await TrafficCoordinator.RequestsAsync(db, ct).ConfigureAwait(false);
        Assert.Equal(2, requests.Length);
        var remote = provider.Db;
        var request = requests[0];
        var p = request.Profile;
        var assignment = await remote.Set<DelegatedProfileEntity>().AsNoTracking()
            .SingleAsync(a => a.OriginId == p.Id, ct).ConfigureAwait(false);
        var binding = assignment.BindingId!;
        var sample = new PersonalMeterReading(assignment.Id, assignment.DeviceId, assignment.PeerId, assignment.OriginId,
            assignment.Generation, binding, 100, 25, now);
        await TrafficCollection.RecordAsync(remote, [sample], ct).ConfigureAwait(false);
        var exchange = publisher.Services.GetRequiredService<IPersonalExchange>();
        var protocol = PanelTarget.Code(p.Protocol);
        var command = new DelegationRequest("traffic", p.Id, p.Generation, protocol, p.InterfaceId, p.RemoteGrantId)
        {
            Traffic = request.Pull
        };

        var other = command with { Grant = Guid.NewGuid() };
        var invalid = await exchange.SendAsync(link.ProviderId, other, ct).ConfigureAwait(false);
        Assert.Null(invalid);
        link.LoseAcknowledgement = true;
        var lost = await exchange.SendAsync(link.ProviderId, command, ct).ConfigureAwait(false);
        Assert.Null(lost);
        link.LoseAcknowledgement = false;
        var reply = await exchange.SendAsync(link.ProviderId, command, ct).ConfigureAwait(false);
        Assert.NotNull(reply?.Traffic);
        var report = reply.Traffic;
        var day = Assert.Single(report.Days);
        Assert.Equal(100, day.Upload);
        Assert.Equal(25, day.Download);
        await TrafficTransfer.ImportAsync(db, setup.Owner, p, report, now, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        await TrafficTransfer.ImportAsync(db, setup.Owner, p, report, now, ct).ConfigureAwait(false);
        var next = sample with { Upload = 127, SampledAt = now.AddDays(1) };
        await TrafficCollection.RecordAsync(remote, [next], ct).ConfigureAwait(false);
        var updated = await exchange.SendAsync(link.ProviderId, command, ct).ConfigureAwait(false);
        Assert.NotNull(updated?.Traffic);
        var tomorrow = next.SampledAt;
        await TrafficTransfer.ImportAsync(db, setup.Owner, p, updated.Traffic, tomorrow, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        await TrafficTransfer.ImportAsync(db, setup.Owner, p, report, tomorrow, ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(db, setup.Owner, tomorrow, ct).ConfigureAwait(false);
        var amount = history.Amount(p.Id);
        Assert.Equal(127, amount.Upload);
        Assert.Equal(25, amount.Download);
        var start = TrafficHistory.Day(tomorrow);
        var later = history.Amount(p.Id, start);
        Assert.Equal(27, later.Bytes);
    }
}
