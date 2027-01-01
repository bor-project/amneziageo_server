using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class SubscriptionPublicationsTests
{
    private const string Id = "Family_f1";

    private const string Host = "subscriptions.example";

    private static readonly ServerConfig Endpoint = ConfigDefaults.Fresh("awg0") with
    {
        Id = 1,
        Host = "vpn.example",
        Address = ["10.0.0.1/24"],
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WatchReleasesTheSlotAndSeesExternalPublicationsAndRevocation()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var publisher = directory.Open();
        var (first, client) = Sample();
        await publisher.PublishAsync(first, Ct).ConfigureAwait(false);
        using var services = Services(store);
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [Host] };
        var path = settings.Prefix + Id;
        var initial = await ReadAsync(services, settings, path).ConfigureAwait(false);
        var tag = initial.Response.Headers.ETag.ToString();
        Assert.NotEmpty(tag);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var changes = services.GetRequiredService<SubscriptionChanges>();
        using var watcher = store.WatchChanges(changes, NullLogger.Instance);
        Assert.NotNull(watcher);
        using var slots = new AnswerSlots(1);
        using var body = new MemoryStream();
        var request = Head(tag);
        request.Response.Body = body;
        var pending = slots.AnswerAsync(() => SubscriptionAnswer.WriteAsync(request, settings, scopes), Ct, request.Response);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, slots.Taken);
        var renamed = client with { Name = "renamed" };
        var (next, _) = Sample(renamed, version: 2);
        await publisher.PublishAsync(next, Ct).ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(5);
        await pending.WaitAsync(timeout, Ct).ConfigureAwait(false);
        var updated = await ReadAsync(services, settings, path).ConfigureAwait(false);
        var current = updated.Response.Headers.ETag.ToString();
        Assert.NotEqual(tag, current);
        Assert.Equal(200, request.Response.StatusCode);
        Assert.Equal(0, body.Length);
        Assert.Equal(current, request.Response.Headers.ETag.ToString());
        Assert.Equal("1", request.Response.Headers[SubscriptionAnswer.MarkHeader].ToString());

        var missed = Head(tag);
        await SubscriptionAnswer.WriteAsync(missed, settings, scopes).WaitAsync(timeout, Ct).ConfigureAwait(false);
        Assert.Equal(200, missed.Response.StatusCode);
        Assert.Equal(current, missed.Response.Headers.ETag.ToString());

        var revoke = Head(current);
        var waiting = SubscriptionAnswer.WriteAsync(revoke, settings, scopes);
        Assert.False(waiting.IsCompleted);
        var disabled = next with { Version = 3, IsEnabled = false };
        await publisher.PublishAsync(disabled, Ct).ConfigureAwait(false);
        await waiting.WaitAsync(timeout, Ct).ConfigureAwait(false);
        Assert.Equal(404, revoke.Response.StatusCode);
        Assert.Empty(revoke.Response.Headers.ETag.ToString());

        DefaultHttpContext Head(string tag)
        {
            var http = new DefaultHttpContext { RequestServices = services, RequestAborted = Ct };
            http.Request.Scheme = "https";
            http.Request.Method = HttpMethods.Head;
            http.Request.Host = new HostString(Host);
            http.Request.Path = path;
            http.Request.Headers.IfNoneMatch = tag;
            return http;
        }
    }

    [Theory]
    [InlineData("http", Host, "\"00000000000000000000000000000000\"")]
    [InlineData("https", "unlisted.example", "\"00000000000000000000000000000000\"")]
    [InlineData("https", Host, "")]
    [InlineData("https", Host, "*")]
    [InlineData("https", Host, "W/\"00000000000000000000000000000000\"")]
    [InlineData("https", Host, "\"0000000000000000000000000000000g\"")]
    public async Task WatchRequiresHttpsAnAllowedNameAndAStrongRevision(
        string scheme,
        string host,
        string validator)
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (first, _) = Sample();
        await store.PublishAsync(first, Ct).ConfigureAwait(false);
        using var services = Services(store);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [Host] };
        var http = new DefaultHttpContext { RequestServices = services, RequestAborted = Ct };
        http.Request.Scheme = scheme;
        http.Request.Method = HttpMethods.Head;
        http.Request.Host = new HostString(host);
        http.Request.Path = settings.Prefix + Id;
        http.Request.Headers.IfNoneMatch = validator;
        await SubscriptionAnswer.WriteAsync(http, settings, scopes).ConfigureAwait(false);
        Assert.Equal(404, http.Response.StatusCode);
        Assert.False(http.Response.Headers.ContainsKey(SubscriptionAnswer.MarkHeader));
        Assert.False(http.Response.Headers.ContainsKey("ETag"));
    }

    [Fact]
    public async Task WatchRechecksPublicationDuringReadAndReturnsNotModifiedOnTimeout()
    {
        const string known = "00000000000000000000000000000000";
        const string latest = "0123456789abcdef0123456789abcdef";
        var clock = new WatchClock();
        var changes = new SubscriptionChanges(clock);
        var http = new DefaultHttpContext { RequestAborted = Ct };
        http.Request.Scheme = "https";
        http.Request.Method = HttpMethods.Head;
        http.Request.Headers.IfNoneMatch = "\"" + known + "\"";
        var reads = 0;
        await changes.WatchAsync(http, _ =>
        {
            if (++reads == 1)
            {
                changes.Published();
                return Task.FromResult<string?>(known);
            }

            return Task.FromResult<string?>(latest);
        }).ConfigureAwait(false);
        Assert.Equal(2, reads);
        Assert.Equal(200, http.Response.StatusCode);
        var current = http.Response.Headers.ETag.ToString();
        http.Request.Headers.IfNoneMatch = current;
        await changes.WatchAsync(http, _ =>
        {
            clock.Advance();
            return Task.FromResult<string?>(latest);
        }).ConfigureAwait(false);
        Assert.Equal(304, http.Response.StatusCode);
        Assert.Equal(current, http.Response.Headers.ETag.ToString());

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        http.RequestAborted = cancel.Token;
        var pending = changes.WatchAsync(http, _ => Task.FromResult<string?>(latest));
        Assert.False(pending.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
    }

    private sealed class WatchClock : TimeProvider
    {
        private long _timestamp;
        public override long GetTimestamp() => _timestamp;
        public void Advance() => _timestamp += 30 * TimestampFrequency;
    }

    [Fact]
    public async Task PublicationVersionsPersistAndRetriesKeepTheirMeaning()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (first, _) = Sample();

        Assert.True(await store.PublishAsync(first, Ct).ConfigureAwait(false));
        Assert.False(await directory.Open().PublishAsync(first, Ct).ConfigureAwait(false));

        var second = first with { Version = 2, Upload = 100 };
        Assert.True(await directory.Open().PublishAsync(second, Ct).ConfigureAwait(false));
        var feed = await store.ReadAsync(Id, Host, Ct).ConfigureAwait(false);
        Assert.NotNull(feed);
        Assert.Equal(100UL, feed.Upload);
        Assert.Equal(first.Configs, feed.Sheets);
        Assert.True(await store.HasKeyAsync(Id, Assert.Single(first.PublicKeys), Ct).ConfigureAwait(false));

        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(first with { Upload = 200 }, Ct))
            .ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(second with { Download = 200 }, Ct))
            .ConfigureAwait(false);

        var third = second with { Version = 3, IsEnabled = false };
        Assert.True(await store.PublishAsync(third, Ct).ConfigureAwait(false));
        var reopened = directory.Open();
        Assert.Null(await reopened.ReadAsync(Id, Host, Ct).ConfigureAwait(false));
        Assert.False(await reopened.HasKeyAsync(Id, Assert.Single(first.PublicKeys), Ct).ConfigureAwait(false));
        Assert.False(await reopened.PublishAsync(third, Ct).ConfigureAwait(false));
        Assert.True(await reopened.PublishAsync(second with { Version = 4 }, Ct).ConfigureAwait(false));
        Assert.NotNull(await store.ReadAsync(Id, Host, Ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task ConcurrentPublicationsKeepOneCompleteVersion()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (first, client) = Sample();
        Assert.True(await store.PublishAsync(first, Ct).ConfigureAwait(false));

        var (left, _) = Sample(client with { Name = "left" }, version: 2);
        var (right, _) = Sample(client with { Name = "right" }, version: 2);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submissions = new[]
        {
            PublishAfterStartAsync(directory.Open(), left, start.Task),
            PublishAfterStartAsync(directory.Open(), right, start.Task),
        };
        start.SetResult();
        var tried = await Task.WhenAll(submissions).ConfigureAwait(false);

        var saved = Assert.Single(tried.OfType<SubscriptionPublication>());
        var feed = await directory.Open().ReadAsync(Id, Host, Ct).ConfigureAwait(false);
        Assert.NotNull(feed);
        Assert.Equal(saved.Configs, feed.Sheets);
        Assert.Equal(Assert.Single(saved.Configs).Link, Assert.Single(feed.Links));
    }

    [Fact]
    public async Task MalformedPublicationsKeepThePreviousVersion()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (first, _) = Sample();
        Assert.True(await store.PublishAsync(first, Ct).ConfigureAwait(false));

        var candidate = first with { Version = 2 };
        var sheet = Assert.Single(first.Configs);
        var invalid = new[]
        {
            candidate with { Format = SubscriptionPublication.CurrentFormat + 1 },
            candidate with { Id = "../outside" },
            candidate with { Version = 0 },
            candidate with { PublicKeys = ["wrong"] },
            candidate with { Configs = [sheet, sheet] },
            candidate with { Configs = [sheet with { MemberId = 0 }] },
            candidate with { Configs = [sheet with { Text = "" }] },
            candidate with { Configs = [sheet with { Link = sheet.Link + "\nvpn://second" }] },
            candidate with { Configs = [null!] },
        };

        foreach (var publication in invalid)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(publication, Ct))
                .ConfigureAwait(false);
        }

        Assert.True(await store.PublishAsync(candidate, Ct).ConfigureAwait(false));
        var feed = await store.ReadAsync(Id, Host, Ct).ConfigureAwait(false);
        Assert.NotNull(feed);
        Assert.Equal(sheet, Assert.Single(feed.Sheets));
    }

    [Fact]
    public async Task TheSameAddressAndItemIdServeTheNextVersion()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (first, client) = Sample();
        using var services = Services(store);
        var settings = SubscriptionDefaults.Settings with { Domains = [Host], Title = "Семья", UpdateHours = 6 };
        var url = "/sub/" + Id;
        var item = url + "/42";
        var firstSheet = Assert.Single(first.Configs);
        Assert.True(await store.PublishAsync(first, Ct).ConfigureAwait(false));

        var previous = await ReadAsync(services, settings, url).ConfigureAwait(false);
        var previousItem = await ReadAsync(services, settings, item).ConfigureAwait(false);
        Assert.Equal(StatusCodes.Status200OK, previous.Response.StatusCode);
        Assert.Equal("1", previous.Response.Headers["X-AmneziaGeo-Subscription"].ToString());
        Assert.Equal("6", previous.Response.Headers["Profile-Update-Interval"].ToString());
        Assert.Equal("base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.Title)),
            previous.Response.Headers["Profile-Title"].ToString());
        Assert.Equal("upload=14; download=26; total=1000; expire=0",
            previous.Response.Headers["Subscription-Userinfo"].ToString());
        Assert.Equal("no-store", previous.Response.Headers.CacheControl.ToString());
        Assert.Equal("Accept", previous.Response.Headers.Vary.ToString());
        Assert.Equal("text/plain; charset=utf-8", previous.Response.ContentType);
        Assert.Equal(firstSheet.Link, Encoding.UTF8.GetString(Convert.FromBase64String(previous.Body)));
        Assert.Equal(firstSheet.Link, previousItem.Body);
        Assert.Equal("1", previousItem.Response.Headers["X-AmneziaGeo-Subscription"].ToString());

        var (second, _) = Sample(client with { Name = "updated" }, version: 2);
        Assert.True(await store.PublishAsync(second, Ct).ConfigureAwait(false));
        var current = await ReadAsync(services, settings, url).ConfigureAwait(false);
        var currentItem = await ReadAsync(services, settings, item).ConfigureAwait(false);
        var currentLink = Assert.Single(second.Configs).Link;
        var revision = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(current.Body)))[..32];
        Assert.Equal(StatusCodes.Status200OK, current.Response.StatusCode);
        Assert.Equal(currentLink, Encoding.UTF8.GetString(Convert.FromBase64String(current.Body)));
        Assert.Equal(currentLink, currentItem.Body);
        Assert.Equal('"' + revision + '"', current.Response.Headers.ETag.ToString());
        Assert.NotEqual(previous.Response.Headers.ETag, current.Response.Headers.ETag);

        var wrongCase = await ReadAsync(services, settings, url.ToLowerInvariant()).ConfigureAwait(false);
        var wrongHost = await ReadAsync(services, settings, url, host: "other.example").ConfigureAwait(false);
        var wrongItem = await ReadAsync(services, settings, url + "/43").ConfigureAwait(false);
        Assert.Equal(StatusCodes.Status404NotFound, wrongCase.Response.StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, wrongHost.Response.StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, wrongItem.Response.StatusCode);
    }

    [Fact]
    public async Task ABrowserReadsThePageAndAnEmptyPublicationRemainsReadable()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var file = Path.Combine(directory.Path, "subscription.html");
        await File.WriteAllTextAsync(file, "<html>" + SubscriptionPage.Mark + "</html>", Ct).ConfigureAwait(false);
        using var services = Services(store, new SubscriptionPage(file));
        var settings = SubscriptionDefaults.Settings;
        var (publication, _) = Sample();
        Assert.True(await store.PublishAsync(publication with { Configs = [] }, Ct).ConfigureAwait(false));

        var path = "/sub/" + Id;
        var page = await ReadAsync(services, settings, path, accept: "text/html").ConfigureAwait(false);
        var links = await ReadAsync(services, settings, path, accept: "text/html;q=0, */*").ConfigureAwait(false);

        Assert.Equal(StatusCodes.Status200OK, page.Response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", page.Response.ContentType);
        Assert.Equal(SubscriptionPage.Policy, page.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal("nosniff", page.Response.Headers.XContentTypeOptions.ToString());
        Assert.Equal("no-referrer", page.Response.Headers["Referrer-Policy"].ToString());
        Assert.Empty(page.Response.Headers["X-AmneziaGeo-Subscription"].ToString());
        Assert.Contains(Id, page.Body, StringComparison.Ordinal);

        Assert.Equal(StatusCodes.Status200OK, links.Response.StatusCode);
        Assert.Equal("text/plain; charset=utf-8", links.Response.ContentType);
        Assert.Equal("1", links.Response.Headers["X-AmneziaGeo-Subscription"].ToString());
        Assert.Empty(links.Body);
    }

    [Fact]
    public async Task OnlyAKnownKeyCanBeHeldByOneDevice()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        using var services = Services(store);
        var settings = SubscriptionDefaults.Settings;
        var (publication, client) = Sample();
        Assert.True(await store.PublishAsync(publication, Ct).ConfigureAwait(false));

        var path = "/sub/" + Id + "/hold";
        var request = JsonSerializer.Serialize(new { key = client.PublicKey });
        var missing = await ReadAsync(services, settings, path, method: "POST", payload: request).ConfigureAwait(false);
        var malformed = await ReadAsync(services, settings, path, method: "POST", device: "a", payload: "{}")
            .ConfigureAwait(false);
        var unmatched = JsonSerializer.Serialize(new { key = ClientDefaults.Fresh(1, "other").PublicKey });
        var denied = await ReadAsync(services, settings, path, method: "POST", device: "a", payload: unmatched)
            .ConfigureAwait(false);
        var taken = await ReadAsync(services, settings, path, method: "POST", device: "a", payload: request)
            .ConfigureAwait(false);
        var busy = await ReadAsync(services, settings, path, method: "POST", device: "b", payload: request)
            .ConfigureAwait(false);
        var dropped = await ReadAsync(services, settings, path, method: "DELETE", device: "a", payload: request)
            .ConfigureAwait(false);
        var available = await ReadAsync(services, settings, path, method: "POST", device: "b", payload: request)
            .ConfigureAwait(false);

        Assert.Equal(StatusCodes.Status400BadRequest, missing.Response.StatusCode);
        Assert.Equal("no-device", Error(missing.Body));
        Assert.Equal(StatusCodes.Status400BadRequest, malformed.Response.StatusCode);
        Assert.Equal("bad-key", Error(malformed.Body));
        Assert.Equal(StatusCodes.Status404NotFound, denied.Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, taken.Response.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, busy.Response.StatusCode);
        Assert.Equal("config-busy", Error(busy.Body));
        Assert.Equal(StatusCodes.Status204NoContent, dropped.Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, available.Response.StatusCode);
    }

    private static string? Error(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("error").GetString();
    }

    private static async Task<SubscriptionPublication?> PublishAfterStartAsync(
        SubscriptionPublications store, SubscriptionPublication publication, Task start)
    {
        await start.ConfigureAwait(false);
        try
        {
            return await store.PublishAsync(publication, Ct).ConfigureAwait(false) ? publication : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    [Fact]
    public async Task MixedViewsKeepLegacyLinksAndStableMemberAddressesAcrossPublications()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (legacy, _) = Sample();
        var first = Vless("one");
        var second = Vless("two");
        var awg = Assert.Single(legacy.Configs);
        var awgId = ConfigItems.Id(awg.MemberId);
        var initial = legacy with
        {
            Format = SubscriptionPublication.CurrentFormat,
            Xray = [first, second],
            Order = [XrayId(first), awgId, XrayId(second)],
        };
        Assert.True(await store.PublishAsync(initial, Ct).ConfigureAwait(false));
        Assert.False(await directory.Open().PublishAsync(initial, Ct).ConfigureAwait(false));
        using var services = Services(directory.Open());
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [Host] };
        var route = settings.Prefix + Id;
        var native = await RequestAsync(services, settings, route).ConfigureAwait(false);
        var awgBytes = Encoding.UTF8.GetBytes(awg.Link);
        Assert.Equal(Convert.ToBase64String(awgBytes), native.Body);

        var mixedPath = route + "?format=mixed";
        var mixed = await RequestAsync(services, settings, mixedPath).ConfigureAwait(false);
        Assert.Equal(200, mixed.Response.StatusCode);
        var rows = Items(mixed.Body);
        Assert.Equal(initial.Order, rows.Select(row => row.Id));
        Assert.Equal(["xray", "awg", "xray"], rows.Select(row => row.Protocol));
        Assert.DoesNotContain("vless://", mixed.Body);
        var awgFile = await RequestAsync(services, settings, rows[1].Url).ConfigureAwait(false);
        Assert.Equal(awg.Link, awgFile.Body);
        var xrayFile = await RequestAsync(services, settings, rows[0].Url).ConfigureAwait(false);
        Assert.Equal(string.Join('\n', first.Links), xrayFile.Body);
        Assert.Equal("\"" + rows[0].Revision + "\"", xrayFile.Response.Headers.ETag.ToString());
        var cached = await RequestAsync(services, settings, rows[0].Url, tag: xrayFile.Response.Headers.ETag)
            .ConfigureAwait(false);
        Assert.Equal(304, cached.Response.StatusCode);

        var raw = await RequestAsync(services, settings, route + "?format=xray-plain").ConfigureAwait(false);
        var encoded = await RequestAsync(services, settings, route + "?format=xray").ConfigureAwait(false);
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Body));
        Assert.Equal(string.Join('\n', first.Links.Concat(second.Links)), raw.Body);
        Assert.Equal(raw.Body, decoded);
        var unchanged = await RequestAsync(services, settings, mixedPath, tag: mixed.Response.Headers.ETag).ConfigureAwait(false);
        Assert.Equal(304, unchanged.Response.StatusCode);

        var reordered = initial with { Version = 2, Order = [XrayId(second), awgId, XrayId(first)] };
        Assert.True(await store.PublishAsync(reordered, Ct).ConfigureAwait(false));
        var reorderedLinks = await RequestAsync(services, settings, route + "?format=xray-plain").ConfigureAwait(false);
        Assert.Equal(string.Join('\n', second.Links.Concat(first.Links)), reorderedLinks.Body);

        var write = initial with { Version = 3, Xray = [second], Order = [XrayId(second), awgId] };
        Assert.True(await store.PublishAsync(write, Ct).ConfigureAwait(false));
        var updated = await RequestAsync(services, settings, mixedPath, tag: mixed.Response.Headers.ETag).ConfigureAwait(false);
        var next = Items(updated.Body);
        Assert.Equal(write.Order, next.Select(row => row.Id));
        Assert.Equal(rows[2].Url, next[0].Url);
        Assert.Equal(rows[2].Revision, next[0].Revision);
        Assert.NotEqual(mixed.Response.Headers.ETag, updated.Response.Headers.ETag);
        var removed = await RequestAsync(services, settings, rows[0].Url).ConfigureAwait(false);
        Assert.Equal(404, removed.Response.StatusCode);
        var old = await RequestAsync(services, settings, route).ConfigureAwait(false);
        Assert.Equal(native.Body, old.Body);
        Assert.Equal(native.Response.Headers.ETag, old.Response.Headers.ETag);
    }

    [Fact]
    public async Task PublishesAllXrayProtocolsAsLinksOrCompleteClientDocuments()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var profile = AllProtocols();
        var publication = new SubscriptionPublication
        {
            Id = Id, Version = 1, Format = SubscriptionPublication.CurrentFormat, Xray = [profile]
        };
        var saved = await store.PublishAsync(publication, Ct).ConfigureAwait(false);
        Assert.True(saved);
        using var services = Services(directory.Open());
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [Host] };
        var route = settings.Prefix + Id;
        var mixedPath = route + "?format=mixed";
        var mixed = await RequestAsync(services, settings, mixedPath).ConfigureAwait(false);
        var items = Items(mixed.Body);
        var member = Assert.Single(items);
        Assert.Equal("xray", member.Protocol);
        var plainPath = route + "?format=xray-plain";
        var encodedPath = route + "?format=xray";
        var raw = await RequestAsync(services, settings, member.Url).ConfigureAwait(false);
        var plain = await RequestAsync(services, settings, plainPath).ConfigureAwait(false);
        var encoded = await RequestAsync(services, settings, encodedPath).ConfigureAwait(false);
        var lines = string.Join('\n', profile.Links);
        var decoded = Convert.FromBase64String(encoded.Body);
        var native = Encoding.UTF8.GetString(decoded);
        Assert.Equal(lines, raw.Body);
        Assert.Equal(lines, plain.Body);
        Assert.Equal(lines, native);
        foreach (var link in profile.Links)
        {
            Assert.DoesNotContain(link, mixed.Body);
        }

        var configStore = SubscriptionPublications.ForConfigs(directory.Path);
        var stored = await configStore.PublishAsync(publication, Ct).ConfigureAwait(false);
        Assert.True(stored);
        using var standalone = Services(configStore);
        var yaml = default(string);
        foreach (var format in new[] { "xray-json", "mihomo", "clash" })
        {
            var path = route + "?format=" + format;
            var direct = member.Url + "?format=" + format;
            var view = await RequestAsync(services, settings, path).ConfigureAwait(false);
            Assert.Equal(200, view.Response.StatusCode);
            var tag = view.Response.Headers.ETag.ToString();
            Assert.NotEmpty(tag);
            var cache = view.Response.Headers.CacheControl.ToString();
            Assert.Equal("no-store", cache);
            var type = format == "xray-json" ? "application/json; charset=utf-8" : "application/yaml; charset=utf-8";
            Assert.Equal(type, view.Response.ContentType);
            var head = await RequestAsync(services, settings, path, "HEAD").ConfigureAwait(false);
            Assert.Equal(200, head.Response.StatusCode);
            Assert.Equal(type, head.Response.ContentType);
            Assert.Empty(head.Body);
            var cached = await RequestAsync(services, settings, path, "HEAD", tag).ConfigureAwait(false);
            Assert.Equal(304, cached.Response.StatusCode);
            Assert.Empty(cached.Body);
            var file = await RequestAsync(standalone, settings, direct, configs: true).ConfigureAwait(false);
            Assert.Equal(200, file.Response.StatusCode);
            Assert.Equal(type, file.Response.ContentType);
            Assert.Equal(view.Body, file.Body);
            var memberTag = file.Response.Headers.ETag.ToString();
            var unchanged = await RequestAsync(standalone, settings, direct, "GET", memberTag, configs: true)
                .ConfigureAwait(false);
            Assert.Equal(304, unchanged.Response.StatusCode);
            if (format == "xray-json")
            {
                using var json = JsonDocument.Parse(view.Body);
                var protocols = json.RootElement.EnumerateArray().Select(profile =>
                    profile.GetProperty("outbounds")[0].GetProperty("protocol").GetString()).ToArray();
                Assert.Equal(["vless", "vmess", "trojan"], protocols);
            }
            else
            {
                Assert.Contains("proxies:", view.Body);
                Assert.Contains("first.example", view.Body);
                Assert.Contains("second.example", view.Body);
                Assert.Contains("third.example", view.Body);
                yaml ??= view.Body;
                Assert.Equal(yaml, view.Body);
            }
        }

        var unsupported = profile.Links[0].Replace("type=tcp", "type=unsupported", StringComparison.Ordinal);
        var invalid = profile with { Links = [profile.Links[0], unsupported] };
        var changed = publication with { Version = 2, Xray = [invalid] };
        var replaced = await store.PublishAsync(changed, Ct).ConfigureAwait(false);
        Assert.True(replaced);
        foreach (var format in new[] { "xray-json", "mihomo", "clash" })
        {
            foreach (var target in new[] { route, member.Url })
            {
                var path = target + "?format=" + format;
                var response = await RequestAsync(services, settings, path, tag: "*").ConfigureAwait(false);
                Assert.Equal(406, response.Response.StatusCode);
                Assert.Empty(response.Body);
            }
        }
    }

    internal static XraySubscriptionMember AllProtocols()
    {
        var id = Guid.NewGuid();
        var credential = Guid.NewGuid();
        var key = new string('A', 43);
        var options = $"type=tcp&security=reality&sni=front.example&pbk={key}&fp=chrome&sid=aa";
        var vless = $"vless://{credential:D}@first.example:443?{options}&encryption=none#VLESS";
        var trojan = $"trojan://{credential:D}@third.example:8443?{options}#Trojan";
        var fields = new
        {
            v = "2", add = "second.example", port = "443", id = credential, aid = "0", scy = "auto",
            net = "tcp", tls = "reality", sni = "front.example", pbk = key, fp = "chrome", sid = "aa", ps = "VMess"
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(fields);
        var vmess = "vmess://" + Convert.ToBase64String(json);
        return new XraySubscriptionMember(id, "Xray", [vless, vmess, trojan]);
    }

    [Fact]
    public async Task MixedPublicationsCheckExpiryAndRejectRollbacks()
    {
        using var directory = new PublicationDirectory();
        var clock = new PublicationClock();
        var store = new SubscriptionPublications(directory.Path, clock);
        var (legacy, _) = Sample();
        var before = clock.GetUtcNow();
        var memberExpiry = before.AddMinutes(1);
        var publicationExpiry = before.AddMinutes(2);
        var profile = Vless("temporary") with { ExpiresAt = memberExpiry };
        var publication = legacy with
        {
            Format = SubscriptionPublication.CurrentFormat,
            Xray = [profile],
            ExpiresAt = publicationExpiry,
        };
        Assert.True(await store.PublishAsync(publication, Ct).ConfigureAwait(false));
        using var services = Services(store);
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [Host] };
        var route = settings.Prefix + Id;
        var direct = route + "/" + XrayId(profile);
        var initial = await RequestAsync(services, settings, direct).ConfigureAwait(false);
        Assert.Equal(200, initial.Response.StatusCode);
        var invalid = publication with { Version = 2, Xray = [profile, profile] };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(invalid, Ct)).ConfigureAwait(false);

        clock.Now = memberExpiry;
        var expired = await RequestAsync(services, settings, direct).ConfigureAwait(false);
        Assert.Equal(404, expired.Response.StatusCode);
        var awg = await RequestAsync(services, settings, route + "?format=mixed").ConfigureAwait(false);
        Assert.Equal("awg", Assert.Single(Items(awg.Body)).Protocol);
        clock.Now = publicationExpiry;
        var xray = await RequestAsync(services, settings, route + "?format=xray").ConfigureAwait(false);
        var mixed = await RequestAsync(services, settings, route + "?format=mixed").ConfigureAwait(false);
        var native = await RequestAsync(services, settings, route).ConfigureAwait(false);
        Assert.Equal(404, xray.Response.StatusCode);
        Assert.Equal(404, mixed.Response.StatusCode);
        Assert.Equal(404, native.Response.StatusCode);
        var key = Assert.Single(legacy.PublicKeys);
        Assert.False(await store.HasKeyAsync(Id, key, Ct).ConfigureAwait(false));

        var renewed = profile with { ExpiresAt = null };
        var restored = publication with { Version = 2, Xray = [renewed], ExpiresAt = null };
        Assert.True(await store.PublishAsync(restored, Ct).ConfigureAwait(false));
        var revoke = restored with { Version = 3, IsEnabled = false };
        Assert.True(await store.PublishAsync(revoke, Ct).ConfigureAwait(false));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(restored, Ct)).ConfigureAwait(false);
        var revoked = await RequestAsync(services, settings, direct).ConfigureAwait(false);
        Assert.Equal(404, revoked.Response.StatusCode);
    }

    private static ConfigItem[] Items(string json)
    {
        using var document = JsonDocument.Parse(json);
        var items = document.RootElement.GetProperty("items");
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return items.Deserialize<ConfigItem[]>(options)!;
    }

    private static string XrayId(XraySubscriptionMember member) => $"xray-{member.Id:D}";

    private static XraySubscriptionMember Vless(string name)
    {
        var credential = Guid.NewGuid();
        var id = Guid.NewGuid();
        var first = $"vless://{credential:D}@first.example:443?security=tls#{name}";
        var second = $"vless://{credential:D}@second.example:443?security=tls#{name}";
        return new XraySubscriptionMember(id, name, [first, second]);
    }

    private sealed class PublicationClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(HttpResponse Response, string Body)> RequestAsync(
        ServiceProvider services,
        SubscriptionSettings settings,
        string url,
        string method = "GET",
        string? tag = null,
        bool configs = false)
    {
        var parts = url.Split('?', 2);
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = Ct };
        context.Request.Scheme = "https";
        context.Request.Method = method;
        context.Request.Host = new HostString(Host);
        context.Request.Path = parts[0];
        if (parts.Length == 2)
        {
            context.Request.QueryString = new QueryString("?" + parts[1]);
        }
        if (tag is not null)
        {
            context.Request.Headers.IfNoneMatch = tag;
        }

        using var body = new MemoryStream();
        context.Response.Body = body;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        if (configs)
        {
            await SubscriptionAnswer.WritePublishedConfigAsync(context, settings, scopes).ConfigureAwait(false);
        }
        else
        {
            await SubscriptionAnswer.WriteAsync(context, settings, scopes).ConfigureAwait(false);
        }
        return (context.Response, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static (SubscriptionPublication Publication, TunnelClient Client) Sample(
        TunnelClient? client = null, long version = 1)
    {
        client ??= ClientDefaults.Fresh(Endpoint.Id, "first") with { Id = 42, Address = ["10.0.0.2/32"] };
        var config = new ClientSheet(client.Name, Endpoint.Name, ClientText.Endpoint(Endpoint), client.Name + ".conf",
            ClientText.Text(Endpoint, client), ClientLink.Link(Endpoint, client), client.Id, Endpoint.Id);
        return (new SubscriptionPublication
        {
            Id = Id,
            Version = version,
            PublicKeys = [client.PublicKey],
            Configs = [config],
            Upload = 14,
            Download = 26,
            Total = 1000,
        }, client);
    }

    private static ServiceProvider Services(SubscriptionPublications store, SubscriptionPage? page = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<ISubscriptionSource>(store)
            .AddSingleton<IXraySubscriptionSource>(store)
            .AddSingleton<ISubscriptionSetSource>(store)
            .AddSingleton<SubscriptionChanges>()
            .AddSingleton<DeviceHolds>();
        if (page is not null)
        {
            services.AddSingleton(page);
        }

        return services.BuildServiceProvider();
    }

    private static async Task<(HttpResponse Response, string Body)> ReadAsync(
        ServiceProvider services,
        SubscriptionSettings settings,
        string path,
        string method = "GET",
        string host = Host,
        string accept = "text/plain, */*",
        string? device = null,
        string? payload = null)
    {
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = Ct };
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        context.Request.Path = path;
        context.Request.Method = method;
        context.Request.Host = new HostString(host);
        context.Request.Headers.Accept = accept;
        if (device is not null)
        {
            context.Request.Headers["X-Hwid"] = device;
        }

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(payload ?? string.Empty));
        if (payload is not null)
        {
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = input.Length;
            context.Request.Body = input;
        }

        using var output = new MemoryStream();
        context.Response.Body = output;
        await SubscriptionAnswer.WriteAsync(context, settings, services.GetRequiredService<IServiceScopeFactory>())
            .ConfigureAwait(false);
        return (context.Response, Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task LegacyConfigVersionsStayLocalAndRefuseMixedStorage()
    {
        using var directory = new PublicationDirectory();
        var store = SubscriptionPublications.ForConfigs(directory.Path);
        var (original, _) = Sample();
        Assert.True(await store.PublishAsync(original, Ct).ConfigureAwait(false));
        var reopened = SubscriptionPublications.ForConfigs(directory.Path);
        await reopened.CheckOwnerAsync(Ct).ConfigureAwait(false);
        Assert.Equal(original.Configs, (await reopened.ReadPublicationAsync(Id, Ct).ConfigureAwait(false))!.Configs);
        var database = Path.Combine(directory.Path, "configs.db");
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={database};Pooling=false");
        await connection.OpenAsync(Ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE FederationReplicas (Body TEXT)";
        await command.ExecuteNonQueryAsync(Ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.CheckOwnerAsync(Ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.ReadAsync(Id, Host, Ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidDataException>(() => reopened.PublishAsync(original, Ct)).ConfigureAwait(false);
        command.CommandText = "DROP TABLE FederationReplicas";
        await command.ExecuteNonQueryAsync(Ct).ConfigureAwait(false);
        await reopened.CheckOwnerAsync(Ct).ConfigureAwait(false);
        Assert.Equal(original.Version, (await reopened.ReadPublicationAsync(Id, Ct).ConfigureAwait(false))!.Version);
        Assert.False(File.Exists(Path.Combine(directory.Path, "subscriptions.db")));
    }

    [Fact]
    public async Task PublishedRoutingBelongsToTheActivePublication()
    {
        using var directory = new PublicationDirectory();
        var store = directory.Open();
        var (original, client) = Sample();
        var id = ConfigItems.Id(client.Id);
        var routes = new MixedRouteData(true, ["192.0.2.0/24"], ["1.1.1.1"], false, []);
        var member = new MixedProfileData(id, routes, [], false);
        var routing = new MixedRoutingSnapshot([member], [], null);
        var current = original with { Format = SubscriptionPublication.CurrentFormat, Routing = routing };
        Assert.True(await store.PublishAsync(current, Ct).ConfigureAwait(false));

        var reloaded = directory.Open();
        var active = await reloaded.ReadSetAsync(Id, Host, Ct).ConfigureAwait(false);
        var publishedProfile = Assert.Single(active!.Routing!.Profiles);
        Assert.Equal(id, publishedProfile.Id);
        Assert.Equal(["1.1.1.1"], publishedProfile.Routes!.Dns);

        var unrelated = member with { Id = "123" };
        var malformed = routing with { Profiles = [unrelated] };
        var foreign = current with { Version = 2, Routing = malformed };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.PublishAsync(foreign, Ct)).ConfigureAwait(false);

        var revoked = current with { Version = 2, IsEnabled = false };
        Assert.True(await store.PublishAsync(revoked, Ct).ConfigureAwait(false));
        Assert.Null(await reloaded.ReadSetAsync(Id, Host, Ct).ConfigureAwait(false));
    }

    private sealed class PublicationDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ag919-subscriptions-");

        public string Path => _root.FullName;

        public SubscriptionPublications Open() => new(Path);

        public void Dispose() => _root.Delete(recursive: true);
    }
}
