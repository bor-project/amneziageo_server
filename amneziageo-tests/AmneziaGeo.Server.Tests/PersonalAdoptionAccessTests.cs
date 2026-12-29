using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Theory]
    [InlineData("expired")]
    [InlineData("spent")]
    [InlineData("blocked")]
    [InlineData("missing-host")]
    public async Task AdoptionRejectsAnUnavailableXraySubscriptionBeforeMovingAnyMember(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var draft = pair.Draft;
        var review = await service.PreviewAsync(draft, ct).ConfigureAwait(false);
        var approved = draft with { Confirmation = review.Confirmation };
        var policy = await db.XrayClientPolicies.SingleAsync(ct).ConfigureAwait(false);
        var now = bench.Clock.Now.ToUnixTimeMilliseconds();
        switch (reason)
        {
            case "expired":
                policy.ExpiryTime = now - 1;
                break;
            case "spent":
                policy.TrafficLimit = 200;
                policy.Upload = 125;
                policy.Download = 75;
                break;
            case "blocked":
                policy.BlockedUntil = now + 60000;
                break;
            case "missing-host":
                var grant = new XrayHostGrantEntity { ClientId = policy.ClientId, HostId = "deleted" };
                db.XrayHostGrants.Add(grant);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(reason));
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var rows = await service.ListAsync(ct).ConfigureAwait(false);
        var candidate = Assert.Single(rows, row => row.Protocol == "xray");
        Assert.Equal("unavailable", candidate.Conflict);
        Assert.Equal("disabled", candidate.Access);
        var refused = await Assert.ThrowsAsync<PanelFault>(() => service.PreviewAsync(draft, ct)).ConfigureAwait(false);
        Assert.Equal("personal-adoption-unavailable", refused.Code);
        var stale = await Assert.ThrowsAsync<PanelFault>(() => service.ApplyAsync(approved, ct)).ConfigureAwait(false);
        Assert.Equal("personal-adoption-unavailable", stale.Code);
        Assert.Empty(db.PersonalOwners);
        Assert.Empty(db.PersonalDevices);
        Assert.Empty(db.PersonalProfiles);
        var peer = await db.Clients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(pair.Peer.SubscriptionId, peer.SubscriptionId);
        var client = await db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Null(client.PersonalDeviceId);
    }

    [Fact]
    public async Task AdoptionRequiresAnotherReviewAfterChangingTheXrayExpiryDate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var review = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        var confirmed = pair.Draft with { Confirmation = review.Confirmation };
        var policy = await db.XrayClientPolicies.SingleAsync(ct).ConfigureAwait(false);
        policy.ExpiryTime = bench.Clock.Now.AddDays(1).ToUnixTimeMilliseconds();
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var updated = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        Assert.NotEqual(review.Confirmation, updated.Confirmation);
        var stale = await Assert.ThrowsAsync<PanelFault>(() => service.ApplyAsync(confirmed, ct)).ConfigureAwait(false);
        Assert.Equal("personal-stale", stale.Code);
        Assert.Empty(db.PersonalProfiles);
    }
}
