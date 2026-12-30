using System.Buffers.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Traffic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    private const long GiB = 1L << 30;
    private const long LaptopAwgDownload = 2 * GiB;
    private const long LaptopUpload = 2 * GiB;
    private const long LaptopDownload = 3 * GiB;
    private const long SubscriptionDownload = 4 * GiB;
    private const long SubscriptionBytes = 6 * GiB;
    private const long AdditionalUpload = 97;

    [Fact]
    public async Task PersonalUsageSignsOnlyOwnProfilesAndKeepsTheManifestETagStable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await TrafficDevicesAsync(bench, ct).ConfigureAwait(false);
        var empty = await ReadUsageAsync(bench, pair.Phone, ct).ConfigureAwait(false);
        Assert.False(empty.Complete);
        Assert.Null(empty.AsOfUtc);
        Assert.Empty(empty.Profiles);
        Assert.Equal(0, empty.Total.Bytes);

        await RecordTrafficAsync(bench, pair, ct).ConfigureAwait(false);
        var asOf = bench.Clock.Now;
        var phone = await ReadUsageAsync(bench, pair.Phone, ct).ConfigureAwait(false);
        var laptop = await ReadUsageAsync(bench, pair.Laptop, ct).ConfigureAwait(false);
        Assert.True(phone.Complete);
        Assert.True(laptop.Complete);
        Assert.Equal(asOf, phone.AsOfUtc);
        Assert.Equal(asOf, laptop.AsOfUtc);
        Assert.Equal(phone.Total, laptop.Total);
        Assert.Equal(LaptopUpload, phone.Total.Upload);
        Assert.Equal(SubscriptionDownload, phone.Total.Download);
        Assert.Equal(0, phone.Current.Upload);
        Assert.Equal(GiB, phone.Current.Download);
        Assert.Equal(LaptopUpload, laptop.Current.Upload);
        Assert.Equal(LaptopDownload, laptop.Current.Download);
        var phoneXray = pair.Phone.Xray;
        var profile = Assert.Single(phone.Profiles, item => item.Id == phoneXray);
        Assert.Equal(GiB, profile.Download);
        Assert.Equal(0, profile.Upload);

        var tick = TimeSpan.FromSeconds(1);
        bench.Clock.Pass(tick);
        await RecordTrafficAsync(bench, pair, ct, phoneUpload: AdditionalUpload).ConfigureAwait(false);
        var updated = await ReadUsageAsync(bench, pair.Phone, ct).ConfigureAwait(false);
        var expectedUpload = phone.Total.Upload + AdditionalUpload;
        Assert.Equal(AdditionalUpload, updated.Current.Upload);
        Assert.Equal(expectedUpload, updated.Total.Upload);
        Assert.Equal(phone.Version, updated.Version);
        var cached = await pair.Phone.Reader.SendAsync(ct, tag: pair.Phone.Index.Tag).ConfigureAwait(false);
        Assert.Equal(304, cached.Status);
        Assert.Empty(cached.Body);
        var stale = TimeSpan.FromMinutes(3);
        bench.Clock.Pass(stale);
        var delayed = await ReadUsageAsync(bench, pair.Phone, ct).ConfigureAwait(false);
        Assert.False(delayed.Complete);
        Assert.Equal(updated.AsOfUtc, delayed.AsOfUtc);
        Assert.Equal(updated.Total, delayed.Total);
        Assert.Equal(updated.Current, delayed.Current);
    }

    [Fact]
    public async Task PersonalUsageCountsOnlyNewBytesWhenSwitchingFromAwgToXrayAndBack()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await TrafficDevicesAsync(bench, ct).ConfigureAwait(false);
        var tick = TimeSpan.FromSeconds(1);
        await CheckAsync("awg", 75, 0).ConfigureAwait(false);
        await SwapAsync().ConfigureAwait(false);
        await CheckAsync("xray", 75, 104).ConfigureAwait(false);
        await SwapAsync().ConfigureAwait(false);
        await CheckAsync("awg", 137, 104).ConfigureAwait(false);
        await CheckAsync("awg", 137, 104).ConfigureAwait(false);

        async Task SwapAsync()
        {
            using var scope = bench.Scopes.CreateScope();
            var reader = scope.ServiceProvider.GetRequiredService<PersonalPanelReader>();
            var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
            var state = await reader.ListAsync(string.Empty, ct).ConfigureAwait(false);
            var owner = Assert.Single(state.Owners);
            var main = Assert.Single(owner.Effective, item => item.Priority == 0);
            var reserve = Assert.Single(owner.Effective, item => item.Priority == 1);
            var promoted = reserve with { Priority = 0 };
            var demoted = main with { Priority = 1 };
            var swap = OwnerEdit(owner) with { Included = [promoted, demoted] };
            var review = await editor.PreviewAsync(swap, ct).ConfigureAwait(false);
            var confirmed = swap with { Confirmation = review.Confirmation };
            await editor.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        }

        async Task CheckAsync(string primary, long awgDownload, long xrayUpload)
        {
            bench.Clock.Pass(tick);
            var phoneIndex = await pair.Phone.Reader.IndexAsync(ct).ConfigureAwait(false);
            var laptopIndex = await pair.Laptop.Reader.IndexAsync(ct).ConfigureAwait(false);
            var phone = pair.Phone with { Index = phoneIndex };
            var laptop = pair.Laptop with { Index = laptopIndex };
            Assert.Equal(primary, phoneIndex.Manifest.Items[0].Protocol);
            Assert.Equal(primary, laptopIndex.Manifest.Items[0].Protocol);
            Assert.Equal(pair.Phone.Awg, phone.Awg);
            Assert.Equal(pair.Phone.Xray, phone.Xray);
            await RecordTrafficAsync(bench, pair, ct, xrayUpload, awgDownload).ConfigureAwait(false);
            var mobile = await ReadUsageAsync(bench, phone, ct).ConfigureAwait(false);
            var other = await ReadUsageAsync(bench, laptop, ct).ConfigureAwait(false);
            Assert.True(mobile.Complete);
            Assert.True(other.Complete);
            var awg = Assert.Single(mobile.Profiles, item => item.Id == phone.Awg);
            var xray = Assert.Single(mobile.Profiles, item => item.Id == phone.Xray);
            Assert.Equal(awgDownload, awg.Download);
            Assert.Equal(0, awg.Upload);
            Assert.Equal(xrayUpload, xray.Upload);
            Assert.Equal(GiB, xray.Download);
            var download = GiB + awgDownload;
            Assert.Equal(download, mobile.Current.Download);
            Assert.Equal(xrayUpload, mobile.Current.Upload);
            Assert.Equal(LaptopUpload, other.Current.Upload);
            Assert.Equal(LaptopDownload, other.Current.Download);
            var totalUp = LaptopUpload + xrayUpload;
            var totalDown = LaptopDownload + download;
            Assert.Equal(totalUp, mobile.Total.Upload);
            Assert.Equal(totalDown, mobile.Total.Download);
            Assert.Equal(mobile.Total, other.Total);
        }
    }

    [Fact]
    public async Task PersonalUsageRejectsUnknownPendingMismatchedAndDisabledDevicesWithoutEnrolling()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var key = NewKey();
        var phone = new Reader(bench, owner.SubscriptionId, owner.Token, "phone", key);
        var path = phone.Root + "/usage?format=mixed";
        await MissingAsync(phone, enroll: true).ConfigureAwait(false);
        var enrolled = await bench.Db.PersonalDevices.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(enrolled);
        phone = await LegacyReaderAsync(bench, owner, "phone", ct, key).ConfigureAwait(false);
        var pending = await phone.IndexAsync(ct, true).ConfigureAwait(false);
        await MissingAsync(phone).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var id = pending.Manifest.Device;
        await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        var index = await phone.IndexAsync(ct).ConfigureAwait(false);
        var active = await phone.SendAsync(ct, path).ConfigureAwait(false);
        Assert.Equal(200, active.Status);
        var wrongKey = new Reader(bench, owner.SubscriptionId, owner.Token, "phone");
        var wrongHardware = new Reader(bench, owner.SubscriptionId, owner.Token, "other", key);
        var token = NewKey();
        var wrongToken = new Reader(bench, owner.SubscriptionId, token, "phone", key);
        await MissingAsync(wrongKey).ConfigureAwait(false);
        await MissingAsync(wrongHardware, enroll: true).ConfigureAwait(false);
        await MissingAsync(wrongToken).ConfigureAwait(false);
        await MissingAsync(phone, method: "HEAD").ConfigureAwait(false);
        await MissingAsync(phone, method: "POST").ConfigureAwait(false);
        await MissingAsync(phone, secure: false).ConfigureAwait(false);
        await MissingAsync(phone, duplicate: true).ConfigureAwait(false);
        var extra = path + "&device=" + id;
        await MissingAsync(phone, url: extra).ConfigureAwait(false);
        var count = await bench.Db.PersonalDevices.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(1, count);
        await manager.SetDeviceAsync(owner.Id, id, false, ct).ConfigureAwait(false);
        await MissingAsync(phone, tag: index.Tag).ConfigureAwait(false);

        async Task MissingAsync(
            Reader reader,
            string? url = null,
            string method = "GET",
            bool secure = true,
            bool duplicate = false,
            bool enroll = false,
            string? tag = null)
        {
            var target = url ?? path;
            var result = await reader.SendAsync(
                ct, target, method, tag, enroll, secure, duplicate).ConfigureAwait(false);
            Assert.Equal(404, result.Status);
            Assert.Empty(result.Body);
            Assert.Empty(result.Tag);
        }
    }

    private static async Task<PersonalUsage> ReadUsageAsync(
        Bench bench,
        TrafficDevice device,
        CancellationToken ct)
    {
        var path = device.Reader.Root + "/usage?format=mixed";
        var index = device.Index;
        var response = await device.Reader.SendAsync(ct, path, tag: index.Tag).ConfigureAwait(false);
        Assert.Equal(200, response.Status);
        Assert.Empty(response.Tag);
        var signed = JsonSerializer.Deserialize<FederationSignedMessage>(response.Body, FederationProtocol.Json);
        Assert.NotNull(signed);
        var manifest = index.Manifest;
        var verifier = ActivatorUtilities.CreateInstance<FederationSignatures>(bench.Services);
        var key = verifier.ReadPublicKey(manifest.SigningKey);
        Assert.NotNull(key);
        var report = verifier.VerifyDocument<PersonalUsage>(signed, key, 1_048_576);
        Assert.NotNull(report);
        Assert.Equal(manifest.Issuer, signed.SenderId);
        Assert.Equal("personal-usage-v1", report.Purpose);
        Assert.Equal(manifest.Issuer, report.Issuer);
        Assert.Equal(manifest.Subscription, report.Subscription);
        Assert.Equal(manifest.Device, report.Device);
        Assert.Equal(manifest.Version, report.Version);
        var raw = Base64Url.DecodeFromChars(signed.Payload);
        using var document = JsonDocument.Parse(raw);
        var expected = new
        {
            report.Purpose, report.Issuer, report.Subscription, report.Device, report.Version,
            report.AsOfUtc, report.Complete,
            Total = new { report.Total.Upload, report.Total.Download },
            Current = new { report.Current.Upload, report.Current.Download },
            Profiles = report.Profiles.Select(p => new { p.Id, p.Upload, p.Download })
        };
        var allowed = JsonSerializer.SerializeToElement(expected, FederationProtocol.Json);
        var matches = JsonElement.DeepEquals(allowed, document.RootElement);
        Assert.True(matches);
        var own = manifest.Items.Select(item => item.Id).Order().ToArray();
        var ids = report.Profiles.Select(item => item.Id).ToArray();
        Assert.All(ids, id => Assert.Contains(id, own));
        if (report.Complete)
        {
            Assert.Equal(own, ids);
        }
        return report;
    }

    private sealed record TrafficDevice(Reader Reader, IndexResponse Index)
    {
        internal Guid Id => Index.Manifest.Device;
        internal Guid Awg => Index.Manifest.Items.Single(p => p.Protocol == "awg").Id;
        internal Guid Xray => Index.Manifest.Items.Single(p => p.Protocol == "xray").Id;
    }

    private sealed record TrafficPair(Guid OwnerId, TrafficDevice Phone, TrafficDevice Laptop);

    private static async Task<TrafficPair> TrafficDevicesAsync(Bench bench, CancellationToken ct)
    {
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var phone = await PreparedReaderAsync(bench, owner, "phone", ct).ConfigureAwait(false);
        var laptop = await PreparedReaderAsync(bench, owner, "laptop", ct).ConfigureAwait(false);
        var first = await phone.IndexAsync(ct, true).ConfigureAwait(false);
        var second = await laptop.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, first.Manifest.Device, true, ct).ConfigureAwait(false);
        await manager.SetDeviceAsync(owner.Id, second.Manifest.Device, true, ct).ConfigureAwait(false);
        var phoneIndex = await phone.IndexAsync(ct).ConfigureAwait(false);
        var laptopIndex = await laptop.IndexAsync(ct).ConfigureAwait(false);
        var mobile = new TrafficDevice(phone, phoneIndex);
        var computer = new TrafficDevice(laptop, laptopIndex);
        return new TrafficPair(owner.Id, mobile, computer);
    }

    private static async Task RecordTrafficAsync(
        Bench bench,
        TrafficPair pair,
        CancellationToken ct,
        long phoneUpload = 0,
        long phoneAwgDownload = 0)
    {
        var db = bench.Db;
        var profiles = await db.PersonalProfiles.AsNoTracking().ToDictionaryAsync(p => p.Id, ct).ConfigureAwait(false);
        var now = bench.Clock.Now;
        var yesterday = now.AddDays(-1);
        var readings = new List<PersonalMeterReading>();
        Sample(pair.Laptop.Awg, GiB, 0, yesterday);
        Sample(pair.Laptop.Awg, GiB, LaptopAwgDownload, now);
        Sample(pair.Laptop.Xray, GiB, GiB, now);
        Sample(pair.Phone.Xray, phoneUpload, GiB, now);
        Sample(pair.Phone.Awg, 0, phoneAwgDownload, now);
        await TrafficCollection.RecordAsync(db, readings, ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();

        void Sample(
            Guid id,
            long upload,
            long download,
            DateTimeOffset time)
        {
            var profile = profiles[id];
            Assert.NotNull(profile.BindingId);
            var reading = new PersonalMeterReading(
                id, profile.DeviceId, null, null, profile.Generation, profile.BindingId, upload, download, time);
            readings.Add(reading);
        }
    }
}
