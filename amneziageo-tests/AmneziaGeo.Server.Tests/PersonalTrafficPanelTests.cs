using System.Net;
using System.Net.Http.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalTrafficGroupsBothProtocolsByDeviceAndIncludesBothDateBoundaries()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await TrafficDevicesAsync(bench, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var reader = PanelClient(bench, app, Scopes.ReadState);
        var path = $"{PanelPath}/{pair.OwnerId}/traffic";
        var unknown = await TrafficRowsAsync(reader, path, ct).ConfigureAwait(false);
        Assert.Equal(7, unknown.Length);
        Assert.All(unknown, row =>
        {
            Assert.Null(row.UpdatedUtc);
            Assert.Equal("unavailable", row.Error);
            Assert.Null(row.Limits);
            Assert.Null(row.RemainingBytes);
            Assert.True(row.Editable);
            Assert.Equal("0", row.Stamp);
        });

        await RecordTrafficAsync(bench, pair, ct).ConfigureAwait(false);
        var today = bench.Clock.Now;
        var yesterday = today.AddDays(-1);
        var both = $"{path}?from={yesterday:yyyy-MM-dd}&to={today:yyyy-MM-dd}";
        var rows = await TrafficRowsAsync(reader, both, ct).ConfigureAwait(false);
        Assert.Equal(7, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal(today, row.UpdatedUtc);
            Assert.Empty(row.Error);
        });
        Check(rows, "owner", pair.OwnerId, LaptopUpload, SubscriptionDownload);
        Check(rows, "device", pair.Phone.Id, 0, GiB);
        Check(rows, "device", pair.Laptop.Id, LaptopUpload, LaptopDownload);
        Check(rows, "profile", pair.Phone.Awg, 0, 0);
        Check(rows, "profile", pair.Phone.Xray, 0, GiB);
        Check(rows, "profile", pair.Laptop.Awg, GiB, LaptopAwgDownload);
        Check(rows, "profile", pair.Laptop.Xray, GiB, GiB);
        TrafficDevice[] devices = [pair.Phone, pair.Laptop];
        foreach (var device in devices)
        {
            foreach (var item in device.Index.Manifest.Items)
            {
                var profile = Assert.Single(rows, row => row.Id == item.Id);
                Assert.Equal(device.Id, profile.DeviceId);
                Assert.Equal(item.Server, profile.ServerId);
                Assert.Equal(item.Protocol, profile.Protocol);
                Assert.NotNull(profile.InterfaceId);
                Assert.NotEmpty(profile.InterfaceId);
                Assert.NotEmpty(profile.Name);
            }
        }

        var firstPath = $"{path}?to={yesterday:yyyy-MM-dd}";
        var first = await TrafficRowsAsync(reader, firstPath, ct).ConfigureAwait(false);
        Check(first, "owner", pair.OwnerId, GiB, 0);
        Check(first, "device", pair.Phone.Id, 0, 0);
        Check(first, "profile", pair.Laptop.Awg, GiB, 0);
        var lastPath = $"{path}?from={today:yyyy-MM-dd}";
        var last = await TrafficRowsAsync(reader, lastPath, ct).ConfigureAwait(false);
        Check(last, "owner", pair.OwnerId, GiB, SubscriptionDownload);
        Check(last, "device", pair.Laptop.Id, GiB, LaptopDownload);
        Check(last, "profile", pair.Laptop.Awg, 0, LaptopAwgDownload);

        var failed = await bench.Db.Set<ProfileTrafficEntity>()
            .SingleAsync(row => row.Id == pair.Phone.Xray, ct).ConfigureAwait(false);
        failed.Error = "apply";
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var later = TimeSpan.FromMinutes(3);
        bench.Clock.Pass(later);
        var delayed = await TrafficRowsAsync(reader, path, ct).ConfigureAwait(false);
        var owner = Assert.Single(delayed, row => row.Scope == "owner");
        var phone = Assert.Single(delayed, row => row.Id == pair.Phone.Id);
        var laptop = Assert.Single(delayed, row => row.Id == pair.Laptop.Id);
        Assert.Equal("apply", owner.Error);
        Assert.Equal("apply", phone.Error);
        Assert.Equal("unavailable", laptop.Error);
        Check(delayed, "owner", pair.OwnerId, LaptopUpload, SubscriptionDownload);
        await app.StopAsync(ct).ConfigureAwait(false);

        static void Check(
            TrafficRow[] entries,
            string scope,
            Guid id,
            long upload,
            long download)
        {
            var row = Assert.Single(entries, r => r.Scope == scope && r.Id == id);
            Assert.Equal(upload, row.UploadBytes);
            Assert.Equal(download, row.DownloadBytes);
        }
    }

    [Fact]
    public async Task PersonalTrafficSavesEachLevelRejectsStaleWritesAndResetsOnlyOneQuota()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await TrafficDevicesAsync(bench, ct).ConfigureAwait(false);
        await RecordTrafficAsync(bench, pair, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var path = $"{PanelPath}/{pair.OwnerId}/traffic";
        var resetPath = path + "/reset";
        var subscriptionQuota = 10 * GiB;
        var profileQuota = 2 * GiB;
        var monthly = new TrafficLimits(true, 80_000_000, 160_000_000, subscriptionQuota, "month", 8000, 16000);
        var weekly = new TrafficLimits(true, 40_000_000, 90_000_000, GiB, "week", QuotaAction: "block");
        var daily = new TrafficLimits(true, 20_000_000, 60_000_000, profileQuota, "day", 800, 1600);
        var subscription = new TrafficEdit("owner", pair.OwnerId, "0", monthly);
        var phone = new TrafficEdit("device", pair.Phone.Id, "0", weekly);
        var xray = new TrafficEdit("profile", pair.Phone.Xray, "0", daily);
        TrafficEdit[] edits = [subscription, phone, xray];
        foreach (var edit in edits)
        {
            using var saved = await api.PutAsJsonAsync(path, edit, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        }
        var prior = bench.Clock.Now.AddDays(-1);
        var range = $"{path}?to={prior:yyyy-MM-dd}";
        var rows = await TrafficRowsAsync(api, range, ct).ConfigureAwait(false);
        var owner = Assert.Single(rows, row => row.Id == subscription.Id);
        var device = Assert.Single(rows, row => row.Id == phone.Id);
        var profile = Assert.Single(rows, row => row.Id == xray.Id);
        Assert.Equal(monthly, owner.Limits);
        Assert.Equal(weekly, device.Limits);
        Assert.Equal(daily, profile.Limits);
        var ownerRemaining = subscriptionQuota - SubscriptionBytes;
        Assert.Equal(SubscriptionBytes, owner.UsedBytes);
        Assert.Equal(ownerRemaining, owner.RemainingBytes);
        Assert.Equal(0, device.DownloadBytes);
        Assert.Equal(GiB, device.UsedBytes);
        Assert.Equal(0, device.RemainingBytes);
        Assert.Equal(GiB, profile.RemainingBytes);
        var old = phone with { Limits = monthly };
        using var stale = await api.PutAsJsonAsync(path, old, ct).ConfigureAwait(false);
        await TrafficErrorAsync(stale, HttpStatusCode.Conflict, "personal-stale", ct).ConfigureAwait(false);
        var command = new TrafficEdit(device.Scope, device.Id, device.Stamp);
        using var reset = await api.PostAsJsonAsync(resetPath, command, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        var tick = TimeSpan.FromSeconds(1);
        bench.Clock.Pass(tick);
        await RecordTrafficAsync(bench, pair, ct, phoneUpload: AdditionalUpload).ConfigureAwait(false);
        using var replay = await api.PostAsJsonAsync(resetPath, command, ct).ConfigureAwait(false);
        await TrafficErrorAsync(replay, HttpStatusCode.Conflict, "personal-stale", ct).ConfigureAwait(false);
        var after = await TrafficRowsAsync(api, path, ct).ConfigureAwait(false);
        var updated = Assert.Single(after, row => row.Id == phone.Id);
        var aggregate = Assert.Single(after, row => row.Id == subscription.Id);
        var current = Assert.Single(after, row => row.Id == xray.Id);
        var other = Assert.Single(after, row => row.Id == pair.Laptop.Id);
        Assert.Equal(weekly, updated.Limits);
        Assert.NotEqual(device.Stamp, updated.Stamp);
        var deviceRemaining = weekly.QuotaBytes - AdditionalUpload;
        var updatedAggregate = owner.UsedBytes + AdditionalUpload;
        var updatedProfile = profile.UsedBytes + AdditionalUpload;
        Assert.Equal(AdditionalUpload, updated.UsedBytes);
        Assert.Equal(deviceRemaining, updated.RemainingBytes);
        Assert.Equal(GiB, updated.DownloadBytes);
        Assert.Equal(updatedAggregate, aggregate.UsedBytes);
        Assert.Equal(updatedProfile, current.UsedBytes);
        Assert.Equal(owner.Stamp, aggregate.Stamp);
        Assert.Equal(profile.Stamp, current.Stamp);
        Assert.Null(other.Limits);
        Assert.Null(other.RemainingBytes);
        await app.StopAsync(ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task PersonalTrafficRequiresPanelPermissionsAndValidatesTargetsAndLimits()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var anonymous = PanelClient(bench, app);
        using var outsider = PanelClient(bench, app, Scopes.ManageAccess);
        using var reader = PanelClient(bench, app, Scopes.ReadState);
        using var writer = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var path = $"{PanelPath}/{owner.Id}/traffic";
        var reset = path + "/reset";
        var limits = new TrafficLimits(true, 12_000, 40_000);
        var edit = new TrafficEdit("owner", owner.Id, "0", limits);
        var command = edit with { Limits = null };
        using var unknown = await anonymous.GetAsync(path, ct).ConfigureAwait(false);
        using var denied = await outsider.GetAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await DeniedAsync(anonymous, HttpStatusCode.Unauthorized).ConfigureAwait(false);
        await DeniedAsync(outsider, HttpStatusCode.Forbidden).ConfigureAwait(false);
        await DeniedAsync(reader, HttpStatusCode.Forbidden).ConfigureAwait(false);

        var badRange = path + "?from=2026-09-10&to=2026-09-01";
        using var reversed = await reader.GetAsync(badRange, ct).ConfigureAwait(false);
        await TrafficErrorAsync(reversed, HttpStatusCode.BadRequest, "personal-invalid", ct).ConfigureAwait(false);
        var missing = Guid.NewGuid();
        var unknownPath = $"{PanelPath}/{missing}/traffic";
        using var absent = await reader.GetAsync(unknownPath, ct).ConfigureAwait(false);
        await TrafficErrorAsync(absent, HttpStatusCode.NotFound, "personal-missing", ct).ConfigureAwait(false);
        var other = edit with { Id = missing };
        using var foreign = await writer.PutAsJsonAsync(path, other, ct).ConfigureAwait(false);
        await TrafficErrorAsync(foreign, HttpStatusCode.NotFound, "personal-missing", ct).ConfigureAwait(false);
        var invalid = limits with { QuotaBytes = GiB, ExceededDownloadBitsPerSecond = 1024 };
        var incomplete = edit with { Limits = invalid };
        using var badLimit = await writer.PutAsJsonAsync(path, incomplete, ct).ConfigureAwait(false);
        await TrafficErrorAsync(badLimit, HttpStatusCode.BadRequest, "personal-invalid", ct).ConfigureAwait(false);
        using var noQuota = await writer.PostAsJsonAsync(reset, command, ct).ConfigureAwait(false);
        await TrafficErrorAsync(noQuota, HttpStatusCode.BadRequest, "personal-invalid", ct).ConfigureAwait(false);
        var rows = await TrafficRowsAsync(reader, path, ct).ConfigureAwait(false);
        var untouched = Assert.Single(rows);
        Assert.Null(untouched.Limits);
        Assert.Equal("0", untouched.Stamp);
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task DeniedAsync(HttpClient client, HttpStatusCode status)
        {
            using var saved = await client.PutAsJsonAsync(path, edit, ct).ConfigureAwait(false);
            using var cleared = await client.PostAsJsonAsync(reset, command, ct).ConfigureAwait(false);
            Assert.Equal(status, saved.StatusCode);
            Assert.Equal(status, cleared.StatusCode);
        }
    }

    private sealed record TrafficResponse(TrafficRow[] Rows);

    private static async Task<TrafficRow[]> TrafficRowsAsync(
        HttpClient client,
        string path,
        CancellationToken ct)
    {
        using var response = await client.GetAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var content = await response.Content.ReadFromJsonAsync<TrafficResponse>(ct).ConfigureAwait(false);
        Assert.NotNull(content);
        return content.Rows;
    }

    private static async Task TrafficErrorAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string code,
        CancellationToken ct)
    {
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Failure>(ct).ConfigureAwait(false);
        Assert.NotNull(error);
        Assert.Equal(code, error.Error);
    }
}
