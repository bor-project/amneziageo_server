using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task AdoptionRejectsAnExistingDeviceRenamedToTheReviewedName()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var original = await ReserveDeviceAsync(bench, owner.Id, "One", ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var draft = new AdoptionRequest(pair.Draft.Profiles, owner.Id, DeviceName: "Tablet");
        var review = await service.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = review.Confirmation };
        using (var scope = bench.Scopes.CreateScope())
        {
            var reader = scope.ServiceProvider.GetRequiredService<PersonalPanelReader>();
            var editor = scope.ServiceProvider.GetRequiredService<PersonalDeviceEditor>();
            var state = await reader.ListAsync(string.Empty, ct).ConfigureAwait(false);
            var active = Assert.Single(state.Owners);
            var rename = new PanelName("TABLET", active.Stamp);
            await editor.RenameAsync(owner.Id, original.Id, null, rename, ct).ConfigureAwait(false);
        }

        var error = await Assert.ThrowsAsync<PanelFault>(() => service.ApplyAsync(confirmed, ct)).ConfigureAwait(false);
        Assert.Equal("personal-duplicate", error.Code);
        var db = bench.Db;
        var unchanged = await db.PersonalDevices.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(original.Id, unchanged.Id);
        Assert.Equal("TABLET", unchanged.Name);
        Assert.Empty(db.PersonalProfiles);
        Assert.Empty(db.Set<PersonalAdoptionEntity>());
        var access = await bench.Clients.HelloAccessAsync(pair.Peer, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Independent, access);
        var client = await db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Null(client.PersonalDeviceId);
    }

    [Fact]
    public async Task AdoptionRejectsConcurrentClaimsForTheSamePairOnDifferentDevices()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var first = await ReserveDeviceAsync(bench, owner.Id, "One", ct).ConfigureAwait(false);
        var second = await ReserveDeviceAsync(bench, owner.Id, "Two", ct).ConfigureAwait(false);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var left = await ReviewedAsync(first.Id).ConfigureAwait(false);
        var right = await ReviewedAsync(second.Id).ConfigureAwait(false);
        var a = ApplyAsync(left);
        var b = ApplyAsync(right);
        gate.SetResult();
        var conflict = await Assert.ThrowsAsync<PanelFault>(() => Task.WhenAll(a, b)).ConfigureAwait(false);
        Assert.Equal("personal-adoption-occupied", conflict.Code);
        var winner = a.IsCompletedSuccessfully ? a : b;
        var accepted = await winner.ConfigureAwait(false);
        var selected = a.IsCompletedSuccessfully ? first.Id : second.Id;
        Assert.Equal(selected, accepted.DeviceId);
        using var scope = bench.Scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var receipt = await db.Set<PersonalAdoptionEntity>().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(selected, receipt.DeviceId);
        var profiles = await db.PersonalProfiles.ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, profiles.Length);
        Assert.All(profiles, item => Assert.Equal(selected, item.DeviceId));
        var accounts = await db.Set<ProfileTrafficEntity>().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, accounts.Length);
        Assert.All(accounts, item => Assert.Equal(selected, item.DeviceId));
        var xray = await db.XrayClients.SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(selected, xray.PersonalDeviceId);

        async Task<AdoptionRequest> ReviewedAsync(Guid id)
        {
            var service = bench.Services.GetRequiredService<PersonalAdoption>();
            var request = new AdoptionRequest(pair.Draft.Profiles, owner.Id, DeviceId: id);
            var review = await service.PreviewAsync(request, ct).ConfigureAwait(false);
            return request with { Confirmation = review.Confirmation };
        }

        async Task<AdoptionResult> ApplyAsync(AdoptionRequest request)
        {
            using var worker = bench.Scopes.CreateScope();
            var service = worker.ServiceProvider.GetRequiredService<PersonalAdoption>();
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            return await service.ApplyAsync(request, ct).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task AdoptionRollsBackOnCancellationAfterSavingBothProfilesBeforeCommit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var review = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        var request = pair.Draft with { Confirmation = review.Confirmation };
        using (var scope = bench.Scopes.CreateScope())
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var worker = scope.ServiceProvider.GetRequiredService<PersonalAdoption>();
            db.SavedChanges += (_, _) =>
            {
                if (db.PersonalProfiles.Local.Count == 2 && db.Set<PersonalAdoptionEntity>().Local.Count == 1)
                {
                    Assert.NotNull(db.Database.CurrentTransaction);
                    stop.Cancel();
                }
            };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.ApplyAsync(request, stop.Token))
                .ConfigureAwait(false);
            Assert.True(stop.IsCancellationRequested);
        }

        using var next = bench.Scopes.CreateScope();
        var reopened = next.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(reopened.PersonalOwners);
        Assert.Empty(reopened.PersonalSubscriptions);
        Assert.Empty(reopened.PersonalDevices);
        Assert.Empty(reopened.PersonalProfiles);
        Assert.Empty(reopened.Set<PersonalAdoptionEntity>());
        Assert.Empty(reopened.Set<ProfileTrafficEntity>());
        var peer = await reopened.Clients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(pair.Peer.SubscriptionId, peer.SubscriptionId);
        var client = await reopened.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Null(client.PersonalDeviceId);
        var retry = next.ServiceProvider.GetRequiredService<PersonalAdoption>();
        var accepted = await retry.ApplyAsync(request, ct).ConfigureAwait(false);
        var receipt = await reopened.Set<PersonalAdoptionEntity>().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(accepted.DeviceId, receipt.DeviceId);
        var profiles = await reopened.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, profiles.Length);
        Assert.All(profiles, item => Assert.Equal(accepted.DeviceId, item.DeviceId));
    }
}
