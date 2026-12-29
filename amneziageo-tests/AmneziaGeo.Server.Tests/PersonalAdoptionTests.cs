using System.Net;
using System.Net.Http.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    private const string AdoptionPath = PanelPath + "/adoption";

    [Fact]
    public async Task AdoptionPreservesCredentialsHistoryAndBindingsAcrossRepeatedPublication()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var peerId = pair.Peer.Id;
        var now = bench.Clock.Now;
        var yesterday = now.AddDays(-1);
        var date = DateOnly.FromDateTime(yesterday.UtcDateTime);
        var day = new TrafficEntity { ClientId = peerId, Day = date, Rx = 10, Tx = 15, SeenRx = 210, SeenTx = 340 };
        var period = new TrafficPeriodEntity
        {
            ClientId = peerId, Period = "month", Generation = "original",
            SeenRx = 200, SeenTx = 330, Rx = 0, Tx = 5, StartedUtc = yesterday, EndsUtc = now, ObservedUtc = yesterday,
        };
        db.Traffic.Add(day);
        db.TrafficPeriods.Add(period);
        var policy = await db.XrayClientPolicies.SingleAsync(ct).ConfigureAwait(false);
        policy.Upload = 300;
        policy.Download = 150;
        policy.TrafficLimit = 2000;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var app = PanelApplication(bench);
        await using var disposable = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        using var viewer = PanelClient(bench, app, Scopes.ReadState);
        using var forbidden = await viewer.GetAsync(AdoptionPath, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var list = await api.GetAsync(AdoptionPath, ct).ConfigureAwait(false);
        var json = await list.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.False(json.Contains(pair.Peer.PrivateKey, StringComparison.Ordinal));
        Assert.False(json.Contains(pair.Peer.SubscriptionId, StringComparison.Ordinal));
        var request = pair.Draft;
        var preview = await AdoptionPreviewAsync(api, request, ct).ConfigureAwait(false);
        Assert.Equal(2, preview.Profiles.Length);
        Assert.Empty(preview.Automatic);
        Assert.False(preview.RestartXray);
        Assert.All(preview.Profiles, item => Assert.Equal("preserved", item.History));
        Assert.Empty(db.PersonalProfiles);
        Assert.Empty(db.PersonalDevices);
        Assert.Empty(db.PersonalOwners);
        var confirmed = request with { Confirmation = preview.Confirmation };
        var first = ApplyAdoptionAsync(api, confirmed, ct);
        var second = ApplyAdoptionAsync(api, confirmed, ct);
        var results = await Task.WhenAll(first, second).ConfigureAwait(false);
        var assigned = results[0];
        Assert.Equal(assigned, results[1]);
        var receipt = await db.Set<PersonalAdoptionEntity>().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(receipt.DeviceId, assigned.DeviceId);
        var awg = await db.Clients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(peerId, awg.Id);
        Assert.Equal(pair.Peer.PublicKey, awg.PublicKey);
        Assert.Equal(pair.Peer.DailyLimit, awg.DailyLimit);
        Assert.Empty(awg.SubscriptionId);
        var permission = await bench.Clients.HelloAccessAsync(pair.Peer, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Personal, permission);
        var xray = await db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(pair.Configuration, xray.Id);
        Assert.Equal(assigned.DeviceId, xray.PersonalDeviceId);
        var store = bench.Services.GetRequiredService<NativeXrayStore>();
        var loaded = await store.LoadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(loaded.Clients);
        var counter = Assert.Single(account.Bindings!.Values);
        Assert.Equal(xray.ProviderEmail, counter.RuntimeEmail);
        Assert.Equal(pair.Configuration, counter.Id);
        var after = await db.XrayClientPolicies.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(policy.TrafficLimit, after.TrafficLimit);
        var registry = bench.Services.GetRequiredService<PersonalDeviceRegistry>();
        var token = await registry.ReadTokenAsync(assigned.OwnerId, assigned.DeviceId, ct).ConfigureAwait(false);
        Assert.NotNull(token);
        var subscription = await db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var hardware = new string('a', 48);
        var proof = new string('b', 64);
        var reader = new Reader(bench, subscription.Id, token, hardware, proof);
        var index = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var manifest = index.Manifest;
        Assert.Equal(assigned.DeviceId, manifest.Device);
        Assert.Equal(2, manifest.Items.Count);
        var member = ConfigItems.Id(peerId);
        var a = Assert.Single(manifest.Items, entry => entry.LegacyMember == member);
        var x = Assert.Single(manifest.Items, entry => entry.LegacyMember == "xray-" + pair.Configuration);
        var files = new Dictionary<string, string>();
        foreach (var item in manifest.Items)
        {
            Assert.Equal("ready", item.State);
            Assert.Equal(manifest.Issuer, item.Server);
            var file = await reader.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(200, file.Status);
            files.Add(item.Url!, file.Body);
        }
        var fingerprint = FederationPublicProfile.FromLink(peerId, files[a.Url!]);
        Assert.NotNull(fingerprint);
        Assert.Equal(awg.PublicKey, fingerprint.ClientPublicKey);
        var same = pair.Xray.Split('#')[0] == files[x.Url!].Split('#')[0];
        Assert.True(same);
        var repeat = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal(index.Tag, repeat.Tag);
        var assignments = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var offline = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(offline, active);
        var plan = await assignments.PreviewAsync(null, [], signals, ct).ConfigureAwait(false);
        Assert.All(plan.Profiles, row => Assert.Equal(AssignmentAction.Keep, row.Plan.Action));
        await db.AloneAsync(() => assignments.ApplyTemplateAsync(plan, signals, ct), ct).ConfigureAwait(false);
        var latest = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(index.Tag, latest.Tag);
        var binding = pair.Configuration.ToString("D");
        var awgReading = new PersonalMeterReading(a.Id, assigned.DeviceId, null, null, a.Generation, member, 214, 349, now)
        {
            CounterGeneration = "original",
        };
        var xrayReading = new PersonalMeterReading(x.Id, assigned.DeviceId, null, null, x.Generation, binding, 3, 5, now);
        using var scope = bench.Scopes.CreateScope();
        var reopened = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await TrafficCollection.RecordAsync(reopened, [awgReading, xrayReading, awgReading], ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(reopened, assigned.OwnerId, now, ct).ConfigureAwait(false);
        var awgTotal = history.Amount(a.Id);
        var xrayTotal = history.Amount(x.Id);
        Assert.Equal(38, awgTotal.Bytes);
        Assert.Equal(458, xrayTotal.Bytes);
        Assert.Equal(2, history.Targets.Length);
        await app.StopAsync(ct).ConfigureAwait(false);
    }

    private sealed record AdoptionPair(
        TunnelClient Peer,
        Guid Configuration,
        AdoptionRequest Draft,
        string Awg,
        string Xray)
    {
        public override string ToString() => nameof(AdoptionPair);
    }

    private static async Task<AdoptionPair> IndependentPairAsync(Bench bench, CancellationToken ct)
    {
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var endpoint = await bench.Db.Configs.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var draft = ClientDefaults.Fresh(endpoint.Id, "first") with { DailyLimit = 4000 };
        var added = await bench.Clients.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var peer = added.Record!;
        var feeds = bench.Services.GetRequiredService<SubscriptionFeed>();
        var legacy = await feeds.ReadAsync(peer.SubscriptionId, "sub.example.test", ct).ConfigureAwait(false);
        Assert.NotNull(legacy);
        var sheet = Assert.Single(legacy.Sheets);
        var inbound = await bench.Db.XrayInterfaces.SingleAsync(ct).ConfigureAwait(false);
        var client = Guid.NewGuid();
        var xray = bench.Services.GetRequiredService<XrayConfigurationService>();
        var input = new XrayConfigurationRequest(client, "second", null);
        var created = await xray.CreateAsync(inbound.Id, input, ct).ConfigureAwait(false);
        Assert.True(created);
        var list = await xray.ListAsync(inbound.Id, ct).ConfigureAwait(false);
        var config = Assert.Single(list);
        var link = Assert.Single(config.Links);
        var member = ConfigItems.Id(peer.Id);
        var id = client.ToString("D");
        var keys = new AdoptionKey[] { new("awg", member), new("xray", id) };
        var request = new AdoptionRequest(keys, OwnerName: "Owner", DeviceName: "Device");
        bench.Db.ChangeTracker.Clear();
        return new AdoptionPair(peer, client, request, sheet.Link, link);
    }

    private static async Task<AdoptionReview> AdoptionPreviewAsync(
        HttpClient api,
        AdoptionRequest request,
        CancellationToken ct)
    {
        using var response = await api.PostAsJsonAsync(AdoptionPath + "/preview", request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await response.Content.ReadFromJsonAsync<AdoptionReview>(ct).ConfigureAwait(false);
        Assert.NotNull(preview);
        return preview;
    }

    private static async Task<AdoptionResult> ApplyAdoptionAsync(
        HttpClient api,
        AdoptionRequest request,
        CancellationToken ct)
    {
        using var response = await api.PostAsJsonAsync(AdoptionPath + "/apply", request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<AdoptionResult>(ct).ConfigureAwait(false);
        Assert.NotNull(result);
        return result;
    }

    [Fact]
    public async Task AdoptionRejectsSharedLinksAndRechecksTheReviewedNames()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var draft = pair.Draft;
        var review = await service.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = review.Confirmation };
        var client = await db.Clients.SingleAsync(ct).ConfigureAwait(false);
        client.Name = "name-in-other-window";
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var stale = await Assert.ThrowsAsync<PanelFault>(() => service.ApplyAsync(confirmed, ct)).ConfigureAwait(false);
        Assert.Equal("personal-stale", stale.Code);
        var xray = await db.XrayClients.SingleAsync(ct).ConfigureAwait(false);
        xray.SubscriptionId = pair.Peer.SubscriptionId;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var shared = await Assert.ThrowsAsync<PanelFault>(() => service.PreviewAsync(draft, ct)).ConfigureAwait(false);
        Assert.Equal("personal-adoption-shared", shared.Code);
        Assert.Empty(db.PersonalDevices);
        Assert.Empty(db.Set<PersonalAdoptionEntity>());
        var access = await bench.Clients.HelloAccessAsync(pair.Peer, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Independent, access);
    }

    [Fact]
    public async Task AdoptionRollsBackBothProtocolsAndAcceptsTheSameConfirmationAfterAWriteFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var review = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        var confirmed = pair.Draft with { Confirmation = review.Confirmation };
        const string fail = "CREATE TRIGGER reject_account BEFORE INSERT ON ProfileTraffic BEGIN SELECT RAISE(ABORT,'usage'); END";
        await db.Database.ExecuteSqlRawAsync(fail, ct).ConfigureAwait(false);
        using (var scope = bench.Scopes.CreateScope())
        {
            var worker = scope.ServiceProvider.GetRequiredService<PersonalAdoption>();
            await Assert.ThrowsAsync<DbUpdateException>(() => worker.ApplyAsync(confirmed, ct)).ConfigureAwait(false);
        }

        Assert.Empty(db.PersonalOwners);
        Assert.Empty(db.PersonalSubscriptions);
        Assert.Empty(db.PersonalDevices);
        Assert.Empty(db.PersonalProfiles);
        Assert.Empty(db.Set<PersonalAdoptionEntity>());
        Assert.Empty(db.Set<ProfileTrafficEntity>());
        var peer = await db.Clients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(pair.Peer.SubscriptionId, peer.SubscriptionId);
        var client = await db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Null(client.PersonalDeviceId);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_account", ct).ConfigureAwait(false);
        await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        Assert.Single(db.Set<PersonalAdoptionEntity>());
        var count = await db.PersonalProfiles.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task AdoptionAssignsOnePeerToThePreparedDeviceAndContinuesAnUndatedCheckpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var device = await ReserveDeviceAsync(bench, owner.Id, "One", ct).ConfigureAwait(false);
        var other = await ReserveDeviceAsync(bench, owner.Id, "Two", ct).ConfigureAwait(false);
        var now = bench.Clock.Now;
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        var day = new TrafficEntity { ClientId = pair.Peer.Id, Day = date, Rx = 10, Tx = 15, SeenRx = 210, SeenTx = 340 };
        bench.Db.Traffic.Add(day);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        bench.Db.ChangeTracker.Clear();
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var key = pair.Draft.Profiles[0];
        var request = new AdoptionRequest([key], owner.Id, DeviceId: device.Id);
        var review = await service.PreviewAsync(request, ct).ConfigureAwait(false);
        var automatic = Assert.Single(review.Automatic);
        Assert.Equal("xray", automatic.Protocol);
        var confirmed = request with { Confirmation = review.Confirmation };
        var result = await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        Assert.Equal(owner.Id, result.OwnerId);
        Assert.Equal(device.Id, result.DeviceId);
        var profile = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.NotEqual(other.Id, profile.DeviceId);
        var reading = new PersonalMeterReading(profile.Id, device.Id, null, null, profile.Generation, key.Id, 216, 347, now)
        {
            CounterGeneration = "first-known",
        };
        await TrafficCollection.RecordAsync(bench.Db, [reading], ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(bench.Db, owner.Id, now, ct).ConfigureAwait(false);
        var amount = history.Amount(profile.Id);
        Assert.Equal(38, amount.Bytes);
        var conflict = request with { DeviceId = other.Id };
        var used = await Assert.ThrowsAsync<PanelFault>(() => service.PreviewAsync(conflict, ct)).ConfigureAwait(false);
        Assert.Equal("personal-adoption-occupied", used.Code);
        var old = await bench.Db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Null(old.PersonalDeviceId);
    }

    [Fact]
    public async Task AdoptionKeepsAnUndividedXrayBalanceSeparateAcrossTwoInbounds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var additional = await PersonalXrayFixture.AddInboundAsync(bench, 8444, ct).ConfigureAwait(false);
        var xray = bench.Services.GetRequiredService<XrayConfigurationService>();
        var id = Guid.NewGuid();
        var input = new XrayConfigurationRequest(id, "second", null, pair.Configuration);
        var created = await xray.CreateAsync(additional, input, ct).ConfigureAwait(false);
        Assert.True(created);
        var db = bench.Db;
        var policy = await db.XrayClientPolicies.SingleAsync(ct).ConfigureAwait(false);
        policy.Upload = 300;
        policy.Download = 150;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var partial = await Assert.ThrowsAsync<PanelFault>(() => service.PreviewAsync(pair.Draft, ct)).ConfigureAwait(false);
        Assert.Equal("personal-adoption-incomplete", partial.Code);
        var value = id.ToString("D");
        var key = new AdoptionKey("xray", value);
        var request = pair.Draft with { Profiles = [pair.Draft.Profiles[1], key] };
        var review = await service.PreviewAsync(request, ct).ConfigureAwait(false);
        Assert.True(review.RestartXray);
        Assert.All(review.Profiles, item => Assert.Equal("aggregate", item.History));
        var confirmed = request with { Confirmation = review.Confirmation };
        var saved = await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        var receipt = await db.Set<PersonalAdoptionEntity>().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(300, receipt.LegacyUpload);
        Assert.Equal(150, receipt.LegacyDownload);
        Assert.Empty(db.Set<ProfileDayEntity>());
        var now = bench.Clock.Now;
        var profiles = await db.PersonalProfiles.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, profiles.Length);
        var readings = profiles.Select((p, index) =>
        {
            var bytes = index + 10;
            return new PersonalMeterReading(p.Id, saved.DeviceId, null, null, p.Generation, p.BindingId!, bytes, 4, now);
        }).ToArray();
        await TrafficCollection.RecordAsync(db, readings, ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(db, saved.OwnerId, now, ct).ConfigureAwait(false);
        var first = history.Amount(profiles[0].Id);
        var second = history.Amount(profiles[1].Id);
        Assert.Equal(14, first.Bytes);
        Assert.Equal(15, second.Bytes);
    }

}
