using System.Buffers.Text;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed class MixedRoutingTests
{
    private const string Host = "vpn.example.test";
    private const string Subscription = "Family_f1";
    private const string Device = "test-device";
    private const string AwgMember = "42";
    private const string Preset = "office";
    private const string Negotiated = "?format=mixed&routing=v1";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly SubscriptionSettings Settings = SubscriptionDefaults.Settings with
    {
        IsEnabled = true,
        Domains = [Host],
    };
    private static readonly string Root = Settings.Prefix + Subscription;

    [Fact]
    public async Task HelloUsesTheNegotiatedManifestRevisionAndOnlyTheMembersSections()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        fixture.KeepAwgRouting();
        var probe = new HelloSubscriptionProbe(HelloSubscriptionProbe.Mixed, Routing: "v1");
        var awg = await fixture.HelloAsync(AwgMember, probe, ct).ConfigureAwait(false);
        Assert.Equal("changed", awg.State);
        Assert.Equal([FeatureNames.Configs, ProfileRoutes.Feature, FeatureNames.Presets], awg.Managed);
        Assert.NotNull(awg.Url);
        var address = new Uri(awg.Url);
        var manifest = await fixture.RequestAsync(address.PathAndQuery, ct).ConfigureAwait(false);
        Assert.Equal(200, manifest.Status);
        Assert.Equal($"\"{awg.Revision}\"", manifest.Tag);

        var held = probe with { Revision = awg.Revision };
        var xray = await fixture.HelloAsync(fixture.XrayMember, held, ct).ConfigureAwait(false);
        Assert.Equal("current", xray.State);
        Assert.Equal(awg.Revision, xray.Revision);
        Assert.Equal([FeatureNames.Configs], xray.Managed);

        var legacyProbe = new HelloSubscriptionProbe(HelloSubscriptionProbe.Mixed);
        var legacy = await fixture.HelloAsync(AwgMember, legacyProbe, ct).ConfigureAwait(false);
        Assert.Equal([FeatureNames.Configs], legacy.Managed);
        Assert.NotEqual(legacy.Revision, awg.Revision);
    }

    [Fact]
    public async Task NegotiatedMixedFilesSeparateNetworkDataAndKeepLegacyDownloads()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var legacyPath = Root + "?format=mixed";
        var legacy = await fixture.RequestAsync(legacyPath, ct).ConfigureAwait(false);
        var original = Read<Manifest>(legacy.Body);
        Assert.Equal(200, legacy.Status);
        Assert.Null(original.RoutingCatalog);
        var legacyAwg = Find(original, AwgMember);
        Assert.Null(legacyAwg.Routes);
        Assert.Null(legacyAwg.Presets);

        var mixedPath = Root + Negotiated;
        var mixed = await fixture.RequestAsync(mixedPath, ct).ConfigureAwait(false);
        var published = Read<Manifest>(mixed.Body);
        Assert.Equal(200, mixed.Status);
        Assert.Equal(1, published.Format);
        var head = await fixture.RequestAsync(mixedPath, ct, method: "HEAD").ConfigureAwait(false);
        Assert.Equal(200, head.Status);
        Assert.Empty(head.Body);
        Assert.Equal(mixed.Tag, head.Tag);

        var awg = Find(published, AwgMember);
        var detached = Assert.IsType<RouteOffer>(awg.Routes);
        Assert.Equal("ready", detached.State);
        Assert.Equal("subscription", detached.Source);
        Assert.Null(detached.Data);
        var assigned = Assert.IsType<Assignment>(awg.Presets);
        Assert.True(assigned.Only);
        var presetId = Assert.Single(assigned.Ids);
        Assert.Equal(Preset, presetId);
        Assert.NotEqual(legacyAwg.Revision, awg.Revision);

        var xray = Find(published, fixture.XrayMember);
        var inlined = Assert.IsType<RouteOffer>(xray.Routes);
        Assert.Equal("ready", inlined.State);
        Assert.Equal("inline", inlined.Source);
        var network = Assert.IsType<RouteBody>(inlined.Data);
        Assert.True(network.FakeDns);
        var pool = Assert.Single(network.Pools);
        var range = Assert.Single(network.Addresses);
        var resolver = Assert.Single(network.Dns);
        Assert.Equal("198.18.0.0/15", pool);
        Assert.Equal("203.0.113.0/24", range);
        Assert.Equal("9.9.9.9", resolver);
        var legacyXray = Find(original, fixture.XrayMember);
        Assert.Equal(legacyXray.Revision, xray.Revision);

        var full = await fixture.RequestAsync(legacyAwg.Url, ct).ConfigureAwait(false);
        var file = await fixture.RequestAsync(awg.Url, ct).ConfigureAwait(false);
        Assert.Equal(200, full.Status);
        Assert.Equal(200, file.Status);
        Assert.Equal(fixture.AwgLink, full.Body);
        var fileRevision = SubscriptionAnswer.ConfigRevision(file.Body);
        Assert.Equal(fileRevision, awg.Revision);

        using var document = OpenLink(file.Body);
        var root = document.RootElement;
        Assert.False(root.TryGetProperty("dns1", out _));
        Assert.False(root.TryGetProperty("dns2", out _));
        var containers = root.GetProperty("containers");
        var container = containers[0].GetProperty("awg");
        var lastConfig = container.GetProperty("last_config").GetString();
        Assert.NotNull(lastConfig);
        using var last = JsonDocument.Parse(lastConfig);
        var text = last.RootElement.GetProperty("config").GetString();
        Assert.NotNull(text);
        Assert.DoesNotContain("DNS =", text, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowedIPs =", text, StringComparison.Ordinal);
        Assert.Contains("Endpoint =", text, StringComparison.Ordinal);
        Assert.Contains("PrivateKey =", text, StringComparison.Ordinal);

        var native = await fixture.RequestAsync(Root, ct).ConfigureAwait(false);
        Assert.Equal(200, native.Status);
        var nativeBytes = Convert.FromBase64String(native.Body);
        var nativeLink = Encoding.UTF8.GetString(nativeBytes);
        Assert.Equal(fixture.AwgLink, nativeLink);
    }

    [Fact]
    public async Task NegotiatedPartsCheckAccessAndChangeRevisionsIndependently()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        var mixedPath = Root + Negotiated;
        var mixed = await fixture.RequestAsync(mixedPath, ct).ConfigureAwait(false);
        var original = Read<Manifest>(mixed.Body);
        var originalAwg = Find(original, AwgMember);
        var routes = Assert.IsType<RouteOffer>(originalAwg.Routes);
        Assert.NotNull(routes.Url);
        var catalog = Assert.IsType<Part>(original.RoutingCatalog);

        var downloaded = await CheckPartAsync(routes.Url, routes.Revision).ConfigureAwait(false);
        var routeBody = Read<RouteBody>(downloaded.Body);
        var range = Assert.Single(routeBody.Addresses);
        var resolver = Assert.Single(routeBody.Dns);
        Assert.Equal("192.0.2.0/24", range);
        Assert.Equal("1.1.1.1", resolver);
        Assert.False(routeBody.FakeDns);
        Assert.Empty(routeBody.Pools);

        var catalogReply = await CheckPartAsync(catalog.Url, catalog.Revision).ConfigureAwait(false);
        var catalogBody = Read<Catalog>(catalogReply.Body);
        var preset = Assert.Single(catalogBody.Presets);
        Assert.Equal(Preset, preset.Id);
        Assert.Equal("Office", preset.Name);
        var source = Assert.Single(catalogBody.Sources.Items);
        Assert.Equal("geoip", source.Kind);

        var foreignDevice = await fixture.RequestAsync(routes.Url, ct, device: "foreign-device")
            .ConfigureAwait(false);
        Assert.Equal(404, foreignDevice.Status);
        var foreignCatalog = await fixture.RequestAsync(catalog.Url, ct, device: "foreign-device")
            .ConfigureAwait(false);
        Assert.Equal(404, foreignCatalog.Status);
        var foreignHost = await fixture.RequestAsync(catalog.Url, ct, host: "other.example.test")
            .ConfigureAwait(false);
        Assert.Equal(404, foreignHost.Status);
        var plain = await fixture.RequestAsync(routes.Url, ct, scheme: "http").ConfigureAwait(false);
        Assert.Equal(404, plain.Status);
        var unnegotiatedPath = Root + "?format=mixed&part=catalog";
        var unnegotiated = await fixture.RequestAsync(unnegotiatedPath, ct)
            .ConfigureAwait(false);
        Assert.Equal(404, unnegotiated.Status);

        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var disconnected = fixture.RequestAsync(mixedPath, interrupted.Token, method: "HEAD", tag: mixed.Tag);
        await interrupted.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disconnected).ConfigureAwait(false);

        var watching = fixture.RequestAsync(mixedPath, ct, method: "HEAD", tag: mixed.Tag);
        fixture.SetDns("1.0.0.1");
        var notice = await watching.ConfigureAwait(false);
        Assert.Equal(200, notice.Status);
        Assert.Empty(notice.Body);
        Assert.NotEqual(mixed.Tag, notice.Tag);
        var changed = await fixture.RequestAsync(mixedPath, ct, tag: mixed.Tag).ConfigureAwait(false);
        Assert.Equal(notice.Tag, changed.Tag);
        Assert.Equal(200, changed.Status);
        Assert.NotEqual(mixed.Tag, changed.Tag);
        var updated = Read<Manifest>(changed.Body);
        var updatedAwg = Find(updated, AwgMember);
        var updatedRoutes = Assert.IsType<RouteOffer>(updatedAwg.Routes);
        Assert.Equal(originalAwg.Revision, updatedAwg.Revision);
        Assert.NotEqual(routes.Revision, updatedRoutes.Revision);
        Assert.NotEqual(routes.Url, updatedRoutes.Url);
        Assert.Equal(catalog, updated.RoutingCatalog);
        var originalXray = Find(original, fixture.XrayMember);
        var updatedXray = Find(updated, fixture.XrayMember);
        Assert.Equal(originalXray.Revision, updatedXray.Revision);
        Assert.Equal(originalXray.Routes?.Revision, updatedXray.Routes?.Revision);

        var stale = await fixture.RequestAsync(routes.Url, ct, tag: downloaded.Tag).ConfigureAwait(false);
        Assert.Equal(412, stale.Status);
        var fresh = await fixture.RequestAsync(updatedRoutes.Url!, ct).ConfigureAwait(false);
        var freshNetwork = Read<RouteBody>(fresh.Body);
        var freshResolver = Assert.Single(freshNetwork.Dns);
        Assert.Equal("1.0.0.1", freshResolver);
        var unchangedCatalog = await fixture.RequestAsync(catalog.Url, ct, tag: catalogReply.Tag)
            .ConfigureAwait(false);
        Assert.Equal(304, unchangedCatalog.Status);

        fixture.RevokeAwg();
        var revoked = await fixture.RequestAsync(updatedRoutes.Url!, ct, tag: fresh.Tag).ConfigureAwait(false);
        Assert.Equal(404, revoked.Status);
        fixture.RevokeSubscription();
        var revokedCatalog = await fixture.RequestAsync(catalog.Url, ct, tag: catalogReply.Tag)
            .ConfigureAwait(false);
        Assert.Equal(404, revokedCatalog.Status);

        async Task<Reply> CheckPartAsync(string url, string revision)
        {
            var reply = await fixture.RequestAsync(url, ct).ConfigureAwait(false);
            Assert.Equal(200, reply.Status);
            var expectedRevision = SubscriptionAnswer.ConfigRevision(reply.Body);
            Assert.Equal(expectedRevision, revision);
            Assert.Equal($"\"{revision}\"", reply.Tag);
            var head = await fixture.RequestAsync(url, ct, method: "HEAD").ConfigureAwait(false);
            Assert.Equal(200, head.Status);
            Assert.Equal(reply.Tag, head.Tag);
            Assert.Empty(head.Body);
            var cached = await fixture.RequestAsync(url, ct, tag: reply.Tag).ConfigureAwait(false);
            Assert.Equal(304, cached.Status);
            Assert.Equal(reply.Tag, cached.Tag);
            Assert.Empty(cached.Body);
            return reply;
        }
    }

    private static T Read<T>(string body)
    {
        var value = JsonSerializer.Deserialize<T>(body, Web);
        return Assert.IsType<T>(value);
    }

    private static Entry Find(Manifest manifest, string id) => Assert.Single(manifest.Items, item => item.Id == id);

    private static JsonDocument OpenLink(string link)
    {
        Assert.StartsWith("vpn://", link);
        var encoded = link.AsSpan("vpn://".Length);
        var packed = Base64Url.DecodeFromChars(encoded);
        using var input = new MemoryStream(packed, 4, packed.Length - 4, writable: false);
        using var compressed = new ZLibStream(input, CompressionMode.Decompress);
        return JsonDocument.Parse(compressed);
    }

    private sealed record Manifest(int Format, Entry[] Items, Part? RoutingCatalog);
    private sealed record Entry(string Id, string Revision, string Url, RouteOffer? Routes, Assignment? Presets);
    private sealed record RouteOffer(string State, string Source, string Revision, string? Url, RouteBody? Data);
    private sealed record Assignment(string[] Ids, bool Only);
    private sealed record Part(string Revision, string Url);
    private sealed record RouteBody(string[] Addresses, string[] Dns, bool FakeDns, string[] Pools);
    private sealed record Catalog(PresetEntry[] Presets, GeoSources Sources);
    private sealed record PresetEntry(string Id, string Name);
    private sealed record GeoSources(GeoSource[] Items);
    private sealed record GeoSource(string Kind);
    private sealed record Reply(int Status, string Tag, string Body);

    private sealed class Fixture : IDisposable, ISubscriptionSource, ISubscriptionSetSource, IXraySubscriptionSource
    {
        private readonly ServiceProvider _services;
        private readonly IServiceScopeFactory _scopes;
        private readonly ServerConfig _endpoint;
        private readonly TunnelClient _client;
        private SubscriptionSet? _snapshot;

        /// <summary>
        /// ctor
        /// </summary>
        public Fixture()
        {
            _endpoint = ConfigDefaults.Fresh("office") with
            {
                Id = 1,
                Host = Host,
                Dns = ["1.1.1.1"],
                AllowedIps = ["192.0.2.0/24"],
            };
            _client = ClientDefaults.Fresh(_endpoint.Id, "first") with { Id = 42, Address = ["10.8.0.2/32"] };
            var awg = Awg(_endpoint);
            AwgLink = Assert.Single(awg.Links);
            var xrayId = Guid.NewGuid();
            var secret = Guid.NewGuid();
            var link = $"vless://{secret:D}@{Host}:443?security=tls#Second";
            var xray = new XraySubscriptionMember(xrayId, "Second", [link]);
            var xrayFeed = new XraySubscription([xray]);
            XrayMember = $"xray-{xrayId:D}";

            var awgRoutes = new MixedRouteData(true, ["192.0.2.0/24"], ["1.1.1.1"], false, []);
            var xrayRoutes = new MixedRouteData(false, ["203.0.113.0/24"], ["9.9.9.9"], true, ["198.18.0.0/15"]);
            var first = new MixedProfileData(AwgMember, awgRoutes, [Preset], true);
            var second = new MixedProfileData(XrayMember, xrayRoutes, [Preset], false);
            var entry = new PresetEntry(Preset, "Office");
            var preset = JsonSerializer.SerializeToElement(entry, Web);
            var geoip = new GeoSource("geoip");
            var sources = new GeoSources([geoip]);
            var sourceCatalog = JsonSerializer.SerializeToElement(sources, Web);
            var routing = new MixedRoutingSnapshot([first, second], [preset], sourceCatalog);
            _snapshot = new SubscriptionSet(awg, xrayFeed) { Routing = routing };

            _services = new ServiceCollection()
                .AddSingleton<ISubscriptionSource>(this)
                .AddSingleton<ISubscriptionSetSource>(this)
                .AddSingleton<IXraySubscriptionSource>(this)
                .AddSingleton<SubscriptionChanges>()
                .BuildServiceProvider();
            _scopes = _services.GetRequiredService<IServiceScopeFactory>();
        }

        public string AwgLink { get; }

        public string XrayMember { get; }

        public Task<ClientFeed?> ReadAsync(string id, string host, CancellationToken ct) =>
            Task.FromResult(id == Subscription ? _snapshot?.Awg : null);

        public Task<bool> HasKeyAsync(string id, string publicKey, CancellationToken ct) =>
            Task.FromResult(id == Subscription && _snapshot?.Awg is not null && publicKey == _client.PublicKey);

        public Task<SubscriptionSet?> ReadSetAsync(string id, string host, CancellationToken ct) =>
            Task.FromResult(id == Subscription ? _snapshot : null);

        public Task<SubscriptionSet?> ReadSetAsync(
            string id,
            string host,
            XraySubscriptionQuery query,
            CancellationToken ct) => Task.FromResult(id == Subscription && query.Device == Device ? _snapshot : null);

        public Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct) =>
            Task.FromResult(id == Subscription ? _snapshot?.Xray : null);

        public async Task<HelloSubscriptionVersion> HelloAsync(
            string member,
            HelloSubscriptionProbe probe,
            CancellationToken ct)
        {
            var context = new DefaultHttpContext { RequestAborted = ct };
            context.Request.Host = new HostString(Host);
            context.Request.Scheme = "https";
            context.Request.Headers[SubscriptionAnswer.DeviceHeader] = Device;
            var state = new SubscriptionState { Current = Settings };
            var hello = new HelloSubscriptions(state, PanelDefaults.Settings, _services);
            var reply = await hello.MixedAsync(context, probe, Subscription, member, false, ct).ConfigureAwait(false);
            return Assert.IsType<HelloSubscriptionVersion>(reply);
        }

        public async Task<Reply> RequestAsync(
            string url,
            CancellationToken ct,
            string method = "GET",
            string? tag = null,
            string host = Host,
            string scheme = "https",
            string device = Device)
        {
            var split = url.Split('?', 2);
            var context = new DefaultHttpContext { RequestServices = _services, RequestAborted = ct };
            var request = context.Request;
            request.Method = method;
            request.Host = new HostString(host);
            request.Scheme = scheme;
            request.Path = split[0];
            if (split.Length > 1)
            {
                request.QueryString = new QueryString("?" + split[1]);
            }

            request.Headers[SubscriptionAnswer.DeviceHeader] = device;
            request.Headers.IfNoneMatch = tag;
            using var response = new MemoryStream();
            context.Response.Body = response;
            await SubscriptionAnswer.WriteAsync(context, Settings, _scopes).ConfigureAwait(false);
            var bytes = response.ToArray();
            var body = Encoding.UTF8.GetString(bytes);
            var entityTag = context.Response.Headers.ETag.ToString();
            return new Reply(context.Response.StatusCode, entityTag, body);
        }

        public void SetDns(string server)
        {
            var current = _snapshot!;
            var routing = current.Routing!;
            var first = routing.Profiles[0];
            var route = first.Routes! with { Dns = [server] };
            var edited = first with { Routes = route };
            var snapshot = routing with { Profiles = [edited, routing.Profiles[1]] };
            var endpoint = _endpoint with { Dns = [server] };
            var awg = Awg(endpoint);
            _snapshot = current with { Awg = awg, Routing = snapshot };
            var changes = _services.GetRequiredService<SubscriptionChanges>();
            changes.Published();
        }

        public void RevokeAwg()
        {
            _snapshot = _snapshot! with { Awg = null };
        }

        public void KeepAwgRouting()
        {
            var current = _snapshot!;
            var routing = current.Routing!;
            var snapshot = routing with { Profiles = [routing.Profiles[0]] };
            _snapshot = current with { Routing = snapshot };
        }

        public void RevokeSubscription()
        {
            _snapshot = null;
        }

        public void Dispose()
        {
            _services.Dispose();
        }

        private ClientFeed Awg(ServerConfig endpoint)
        {
            var text = ClientText.Text(endpoint, _client);
            var link = ClientLink.Link(endpoint, _client);
            var address = ClientText.Endpoint(endpoint);
            var sheet = new ClientSheet(_client.Name, endpoint.Name, address, "first.conf", text, link, _client.Id, endpoint.Id);
            return new ClientFeed([link], 0, 0, 0) { Sheets = [sheet] };
        }
    }
}
#pragma warning restore xUnit1030
