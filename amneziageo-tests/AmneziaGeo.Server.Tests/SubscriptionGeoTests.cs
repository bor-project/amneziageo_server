using System.Security.Cryptography;
using AmneziaGeo.Server.Api.Geo;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Geo.Format;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class SubscriptionGeoTests
{
    private static readonly SubscriptionSettings Settings = new()
    {
        Path = "subscriptions",
        Domains = ["vpn.example.test"]
    };

    private static readonly Uri Origin = new("https://admin:secret@vpn.example.test:9443/private?token=hidden");

    private const string AttributedSite =
        "0a360a0841472d4d4544494112180803120c6578616d706c652e746573741a060a02636e10011209080112055e666f6f2412051203626172";

    [Fact]
    public async Task OrderAndRemovalMatchTheGeoIndexForEveryCategory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        var all = await bench.Geo.ListAsync(ct).ConfigureAwait(false);
        var first = all.Single(source => source.Name == "geoip");
        var project = all.Single(source => source.Name == "amneziageo");
        var site = all.Single(source => source.Name == "amneziageo-geosite");
        var baseRanges = GeoBuilder.Ip(("RU", ["192.0.2.0/24"]), ("US", ["203.0.113.0/24"]));
        var projectRanges = GeoBuilder.Ip(
            ("RU", ["198.51.100.0/24"]), ("RU", ["192.0.2.0/28"]),
            ("US", []), ("AG-NET", ["2001:db8::/32", "10.0.0.0/8"]));
        var regular = GeoBuilder.Site(("AG-MEDIA", ["old.test"]));
        var media = Convert.FromHexString(AttributedSite);
        await bench.GeoFiles.WriteAsync(first.Name, baseRanges, ct).ConfigureAwait(false);
        await bench.GeoFiles.WriteAsync(project.Name, projectRanges, ct).ConfigureAwait(false);
        await bench.GeoFiles.WriteAsync("geosite", regular, ct).ConfigureAwait(false);
        await bench.GeoFiles.WriteAsync(site.Name, media, ct).ConfigureAwait(false);

        var snapshot = await CheckIndexAsync(bench, ct).ConfigureAwait(false);
        Assert.Equal(["AG-NET", "RU", "US"], snapshot.IpKeys);
        Assert.Equal(["AG-MEDIA"], snapshot.SiteKeys);
        var body = Download(bench, snapshot, GeoKind.Site);
        Assert.Equal(media, body);
        var domains = GeoSiteDatabase.Domains(body, "ag-media");
        var kinds = domains.Select(domain => domain.Kind).ToArray();
        Assert.Equal([GeoDomainKind.Full, GeoDomainKind.Regex, GeoDomainKind.Plain], kinds);

        await bench.Geo.MoveAsync(project.Id, true, ct, first.Id).ConfigureAwait(false);
        var moved = await CheckIndexAsync(bench, ct).ConfigureAwait(false);
        Assert.NotEqual(snapshot.Revision, moved.Revision);
        var disabled = site with { IsEnabled = false };
        await bench.Geo.ChangeAsync(site.Id, disabled, ct).ConfigureAwait(false);
        var changed = await CheckIndexAsync(bench, ct).ConfigureAwait(false);
        Assert.NotEqual(moved.Revision, changed.Revision);
        var remaining = Download(bench, changed, GeoKind.Site);
        Assert.Equal(regular, remaining);

        await bench.Geo.RemoveAsync(project.Id, ct).ConfigureAwait(false);
        var removed = await CheckIndexAsync(bench, ct).ConfigureAwait(false);
        Assert.Equal(["RU", "US"], removed.IpKeys);
        await bench.Geo.RemoveAsync(first.Id, ct).ConfigureAwait(false);
        var onlyDomains = await CheckIndexAsync(bench, ct).ConfigureAwait(false);
        Assert.Empty(onlyDomains.IpKeys);
        var regularSite = all.Single(source => source.Name == "geosite");
        await bench.Geo.RemoveAsync(regularSite.Id, ct).ConfigureAwait(false);
        var geo = bench.Services.GetRequiredService<ISubscriptionGeo>();
        var missing = await geo.ReadAsync(ct).ConfigureAwait(false);
        Assert.Null(missing);
    }

    [Fact]
    public async Task InvalidChangesKeepThePublishedPairAndAValidRefreshReplacesItOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        var initial = await ProjectAsync(bench, ct).ConfigureAwait(false);
        var geo = bench.Services.GetRequiredService<ISubscriptionGeo>();
        var all = await bench.Geo.ListAsync(ct).ConfigureAwait(false);
        var site = all.Single(source => source.Name == "amneziageo-geosite");
        var ip = all.Single(source => source.Name == "amneziageo");
        await bench.Geo.FailAsync(site.Id, "timeout", ct).ConfigureAwait(false);
        var unchanged = await geo.ReadAsync(ct).ConfigureAwait(false);
        Assert.Same(initial, unchanged);

        var ranges = GeoBuilder.Ip(("AG-NET", ["192.0.2.0/24"]));
        var broken = Convert.FromHexString("0a080a02525512021206");
        await bench.GeoFiles.WriteAsync(ip.Name, ranges, ct).ConfigureAwait(false);
        await bench.GeoFiles.WriteAsync(site.Name, broken, ct).ConfigureAwait(false);
        var failed = await geo.ReadAsync(ct).ConfigureAwait(false);
        Assert.Same(initial, failed);
        var old = Download(bench, initial, GeoKind.Ip);
        Assert.NotEqual(ranges, old);
        var restart = ActivatorUtilities.CreateInstance<SubscriptionGeo>(bench.Services);
        var restored = await restart.ReadAsync(ct).ConfigureAwait(false);
        Assert.Equal(initial.Revision, restored?.Revision);
        Assert.Equal(initial.Updated, restored?.Updated);

        var data = Convert.FromHexString(AttributedSite);
        await SaveAsync(bench, site, data, ct).ConfigureAwait(false);
        var reads = Enumerable.Range(0, 5).Select(_ => geo.ReadAsync(ct)).ToArray();
        var answers = await Task.WhenAll(reads).ConfigureAwait(false);
        var current = answers[0];
        Assert.NotNull(current);
        Assert.All(answers, answer => Assert.Same(current, answer));
        Assert.NotEqual(initial.Revision, current.Revision);
        var advanced = current.Updated.ToUnixTimeSeconds() > initial.Updated.ToUnixTimeSeconds();
        Assert.True(advanced);
        var retained = Download(bench, initial, GeoKind.Ip);
        var replaced = Download(bench, current, GeoKind.Ip);
        var preserved = Download(bench, current, GeoKind.Site);
        Assert.Equal(old, retained);
        Assert.Equal(ranges, replaced);
        Assert.Equal(data, preserved);
        await SaveAsync(bench, ip, ranges, ct).ConfigureAwait(false);
        var same = await geo.ReadAsync(ct).ConfigureAwait(false);
        Assert.Equal(current.Revision, same?.Revision);
        Assert.Equal(current.Updated, same?.Updated);
    }

    [Fact]
    public async Task DownloadsUsePublicVersionedHttpsLinksAndSupportHeadAndConditionalRequests()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        var pair = await ProjectAsync(bench, ct).ConfigureAwait(false);
        var link = pair.Address(Settings, Origin, GeoKind.Site);
        var expected = $"https://vpn.example.test:9443/subscriptions/geo/{pair.Revision}/geosite.dat";
        Assert.Equal(expected, link);
        var url = new Uri(link);
        var get = await RequestAsync(bench, url).ConfigureAwait(false);
        Assert.Equal(200, get.Response.StatusCode);
        var expectedBody = Convert.FromHexString(AttributedSite);
        var body = (MemoryStream)get.Response.Body;
        var actual = body.ToArray();
        Assert.Equal(expectedBody, actual);
        var head = await RequestAsync(bench, url, method: "HEAD").ConfigureAwait(false);
        Assert.Equal(get.Response.ContentLength, head.Response.ContentLength);
        Assert.Equal(0, head.Response.Body.Length);
        var tag = get.Response.Headers.ETag.ToString();
        Assert.NotEmpty(tag);
        var cached = await RequestAsync(bench, url, tag: tag).ConfigureAwait(false);
        Assert.Equal(304, cached.Response.StatusCode);
        Assert.Equal(0, cached.Response.Body.Length);
        var plain = await RequestAsync(bench, url, scheme: "http").ConfigureAwait(false);
        var foreign = await RequestAsync(bench, url, host: "other.example.test").ConfigureAwait(false);
        var post = await RequestAsync(bench, url, method: "POST").ConfigureAwait(false);
        var absentRevision = new string('a', 64);
        var absentLink = link.Replace(pair.Revision, absentRevision, StringComparison.Ordinal);
        var absentUrl = new Uri(absentLink);
        var missing = await RequestAsync(bench, absentUrl).ConfigureAwait(false);
        Assert.Equal(404, plain.Response.StatusCode);
        Assert.Equal(404, foreign.Response.StatusCode);
        Assert.Equal(405, post.Response.StatusCode);
        Assert.Equal(404, missing.Response.StatusCode);
    }

    private static async Task<SubscriptionGeoFiles> CheckIndexAsync(Bench bench, CancellationToken ct)
    {
        var geo = bench.Services.GetRequiredService<ISubscriptionGeo>();
        var result = await geo.ReadAsync(ct).ConfigureAwait(false);
        Assert.NotNull(result);
        var sources = await bench.Geo.ListAsync(ct).ConfigureAwait(false);
        var index = GeoIndex.Load(sources, bench.GeoFiles);
        if (result.IpKeys.Length != 0)
        {
            var data = Download(bench, result, GeoKind.Ip);
            foreach (var key in result.IpKeys)
            {
                var expected = index.Cidrs(key);
                var actual = GeoIpDatabase.Cidrs(data, key);
                Assert.Equal(expected, actual);
            }
        }

        if (result.SiteKeys.Length != 0)
        {
            var data = Download(bench, result, GeoKind.Site);
            foreach (var key in result.SiteKeys)
            {
                var expected = index.Domains(key);
                var actual = GeoSiteDatabase.Domains(data, key);
                Assert.Equal(expected, actual);
            }
        }

        return result;
    }

    private static async Task<SubscriptionGeoFiles> ProjectAsync(Bench bench, CancellationToken ct)
    {
        var ip = GeoBuilder.Ip(("AG-NET", ["198.51.100.0/24", "2001:db8::/32"]));
        var site = Convert.FromHexString(AttributedSite);
        await bench.GeoFiles.WriteAsync("amneziageo", ip, ct).ConfigureAwait(false);
        await bench.GeoFiles.WriteAsync("amneziageo-geosite", site, ct).ConfigureAwait(false);
        return await CheckIndexAsync(bench, ct).ConfigureAwait(false);
    }

    private static async Task SaveAsync(Bench bench, GeoSource source, byte[] data, CancellationToken ct)
    {
        var digest = SHA256.HashData(data);
        var hash = Convert.ToHexStringLower(digest);
        var download = new GeoDownload(true, bench.Clock.Now, hash, 1, data.Length, string.Empty, string.Empty);
        var fetched = new GeoFetched(download, data);
        var result = await bench.Geo.SaveDownloadAsync(source, fetched, ct).ConfigureAwait(false);
        Assert.True(result.IsOk);
    }

    private static byte[] Download(Bench bench, SubscriptionGeoFiles files, string kind)
    {
        var reader = bench.Services.GetRequiredService<ISubscriptionGeoDownloads>();
        using var stream = reader.Open(files.Revision, kind);
        Assert.NotNull(stream);
        using var target = new MemoryStream();
        stream.CopyTo(target);
        return target.ToArray();
    }

    private static async Task<DefaultHttpContext> RequestAsync(
        Bench bench,
        Uri uri,
        string method = "GET",
        string scheme = "https",
        string host = "vpn.example.test",
        string? tag = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        context.Request.Path = uri.AbsolutePath;
        context.Response.Body = new MemoryStream();
        if (tag is not null)
        {
            context.Request.Headers.IfNoneMatch = tag;
        }

        var scopes = bench.Services.GetRequiredService<IServiceScopeFactory>();
        await SubscriptionAnswer.WriteAsync(context, Settings, scopes).ConfigureAwait(false);
        return context;
    }

    internal static void Register(IServiceCollection services)
    {
        var settings = new ConfigurationManager();
        services.AddGeo(settings);
    }
}

#pragma warning restore xUnit1030
