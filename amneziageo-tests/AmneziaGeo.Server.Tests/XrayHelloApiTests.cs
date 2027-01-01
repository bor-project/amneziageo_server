using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Geo.Files;
using AmneziaGeo.Server.Routing.Template;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class XrayHelloApiTests
{
    [Theory]
    [InlineData(GeoKind.Ip, "amneziageo")]
    [InlineData(GeoKind.Site, "amneziageo-geosite")]
    public async Task PanelServesAdvertisedGeoFilesWithItsPrefixAndEntityTag(string kind, string name)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var sources = await bench.Geo.ListAsync(ct).ConfigureAwait(false);
        var source = sources.Single(item => item.Name == name);
        var data = "example data"u8.ToArray();
        var hash = SHA256.HashData(data);
        var digest = Convert.ToHexStringLower(hash);
        var download = new GeoDownload(true, bench.Clock.Now, digest, 1, data.Length, string.Empty, string.Empty);
        await bench.GeoFiles.WriteAsync(name, data, ct).ConfigureAwait(false);
        await bench.Geo.StampAsync(source.Id, download, ct).ConfigureAwait(false);

        using var certificate = Certificate(bench.Clock.Now);
        var builder = Application(certificate);
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var state = new SubscriptionState();
        var feed = new Feed();
        await using var app = Panel(builder, bench, state, signer, feed, []);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = Client(app, certificate);
        var path = $"/panel/api/geo-data/{kind}.dat";
        using var head = new HttpRequestMessage(HttpMethod.Head, path);
        using var headers = await client.SendAsync(head, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, headers.StatusCode);
        Assert.Equal(data.Length, headers.Content.Headers.ContentLength);
        var expectedTag = $"\"{digest}\"";
        Assert.Equal(expectedTag, headers.Headers.ETag?.Tag);
        var actual = await client.GetByteArrayAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(data, actual);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.IfNoneMatch.Add(headers.Headers.ETag!);
        using var cached = await client.SendAsync(request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);

        using var unrelated = await client.GetAsync("/panel/api/geo-data/custom.dat", ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, unrelated.StatusCode);
        var disabled = source with { IsEnabled = false };
        await bench.Geo.ChangeAsync(source.Id, disabled, ct).ConfigureAwait(false);
        using var missing = await client.GetAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task HttpsOfferBindsTheExportAndKeepsAbsenceAndRevocationSeparate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        using var certificate = Certificate(bench.Clock.Now);
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var credential = Guid.NewGuid();
        var account = Account();
        var first = Binding(bench.Db, firstId, account, "one");
        var second = Binding(bench.Db, secondId, account, "two");
        var mtu = new SettingValue("mtu", true, "1390");
        var sections = new ProfileSettings(3, [mtu]);
        first.ClientSettingsJson = sections.Encode();
        bench.Db.XrayConfigurations.AddRange(first, second);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var preset = new RoutingPreset { Name = "Policy", Proxy = ["domain:example.test"], ReadOnly = true };
        var saved = await bench.Presets.AddAsync(preset, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var template = new ClientTemplate
        {
            Name = TemplateDefaults.Name, DnsMode = DnsChoice.Own, Dns = ["9.9.9.9"],
            Presets = [saved.Record!.Id], PresetsOnly = true,
        };
        var changed = await bench.Templates.ChangeDefaultAsync(template, null, ct).ConfigureAwait(false);
        Assert.True(changed.IsOk, changed.Message);

        var firstLink = $"vless://{credential:D}@same.example.test:443?type=xhttp&security=reality#Alpha";
        var secondLink = $"vless://{credential:D}@same.example.test:443?type=grpc&security=tls#Beta";
        var feed = new Feed
        {
            Current = new XraySubscription([new(first.Id, "Alpha", [firstLink]), new(second.Id, "Beta", [secondLink])]),
        };
        var rows = new[] { Row(first, firstLink), Row(second, secondLink) };
        var subscriptions = new SubscriptionState { Current = new SubscriptionSettings { IsEnabled = true } };
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var builder = Application(certificate);
        builder.Configuration[$"XrayHello:Profiles:{first.Id:D}:TemplateId"] = "0";
        await using var app = Panel(builder, bench, subscriptions, signer, feed, rows);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = Client(app, certificate);
        var exported = await client.GetFromJsonAsync<XrayConfigurationView[]>("/panel/export", ct).ConfigureAwait(false);
        var alpha = Assert.Single(exported![0].Links);
        var beta = Assert.Single(exported[1].Links);
        Assert.EndsWith("#Alpha", alpha, StringComparison.Ordinal);
        Assert.Equal(credential.ToString("D"), XraySubscriptionMember.VlessAddress(alpha)!.UserInfo);
        var (alphaSigned, alphaTicket, alphaKey) = ReadTicket(alpha, signer);
        var (betaSigned, betaTicket, _) = ReadTicket(beta, signer);
        Assert.Equal(first.Id, alphaTicket.Profile);
        Assert.Equal(second.Id, betaTicket.Profile);
        Assert.Equal(first.InterfaceId, alphaTicket.Node);
        Assert.Equal(second.InterfaceId, betaTicket.Node);
        Assert.Equal(alphaTicket.Subscription, betaTicket.Subscription);
        Assert.NotEqual(alphaTicket.Fingerprint, betaTicket.Fingerprint);
        var shared = new Uri(client.BaseAddress!, "/panel/api/hello");
        Assert.Equal(shared.AbsoluteUri, alphaTicket.Address);
        Assert.False(MatchesLink(secondLink, alphaTicket));
        Assert.True(MatchesLink(firstLink, alphaTicket));

        var nonce = FederationSignatures.NewNonce();
        var initial = await AskAsync(alphaSigned, nonce).ConfigureAwait(false);
        var accepted = Verify(initial, alphaSigned, alphaTicket, alphaKey, nonce, 0);
        Assert.Equal("offered", accepted.Status);
        Assert.Equal(FeatureNames.Server, accepted.Offer!.Server);
        var alphaFeatures = accepted.Offer.Features;
        Assert.DoesNotContain(ProfileRoutes.Feature, alphaFeatures.Keys);
        Assert.DoesNotContain(ClientSettingsSnapshot.Feature, alphaFeatures.Keys);
        Assert.DoesNotContain(HelloSubscriptionVersion.Feature, alphaFeatures.Keys);
        var probe = new HelloSubscriptionProbe(HelloSubscriptionProbe.Mixed);
        var mixedNonce = FederationSignatures.NewNonce();
        var mixedReply = await AskAsync(alphaSigned, mixedNonce, probe).ConfigureAwait(false);
        var mixed = Verify(mixedReply, alphaSigned, alphaTicket, alphaKey, mixedNonce, 0);
        var version = Read<HelloSubscriptionVersion>(mixed.Offer!.Features, HelloSubscriptionVersion.Feature);
        Assert.Equal("changed", version.State);
        var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
        var feedReply = await HelloFeedChecks.ReadAsync(scopes, subscriptions.Current, version.Url!, ct)
            .ConfigureAwait(false);
        var expectedTag = $"\"{version.Revision}\"";
        Assert.Equal(expectedTag, feedReply.Tag);
        var known = probe with { Revision = version.Revision };
        var knownNonce = FederationSignatures.NewNonce();
        var knownReply = await AskAsync(alphaSigned, knownNonce, known).ConfigureAwait(false);
        var current = Verify(knownReply, alphaSigned, alphaTicket, alphaKey, knownNonce, 0);
        var stampVersion = Read<HelloSubscriptionVersion>(current.Offer!.Features, HelloSubscriptionVersion.Feature);
        Assert.Equal("current", stampVersion.State);
        Assert.Equal(version.Revision, stampVersion.Revision);
        client.DefaultRequestHeaders.Add(ClientSettingsSnapshot.Header, "v1");
        client.DefaultRequestHeaders.Add(ProfileRoutes.Header, "v1");
        var firstNonce = FederationSignatures.NewNonce();
        var full = await AskAsync(alphaSigned, firstNonce).ConfigureAwait(false);
        var withRoutes = Verify(full, alphaSigned, alphaTicket, alphaKey, firstNonce, 0);
        var routes = Read<ProfileRoutes>(withRoutes.Offer!.Features, ProfileRoutes.Feature);
        var configuration = Read<ClientSettingsSnapshot>(withRoutes.Offer.Features, ClientSettingsSnapshot.Feature);
        var profileKey = first.Id.ToString("D");
        Assert.Equal(alphaSigned.SenderId, configuration.Issuer);
        Assert.Equal(profileKey, configuration.Profile);
        Assert.Equal("xray", configuration.Protocol);
        Assert.Equal(3, configuration.Revision);
        var section = Assert.Single(configuration.Sections);
        Assert.True(section.Required);
        Assert.Equal("1390", section.Value);
        Assert.Equal("hello", routes.Source);
        Assert.Equal("ready", routes.State);
        var dnsAddress = Assert.Single(routes.Dns!);
        Assert.Equal("9.9.9.9", dnsAddress);
        client.DefaultRequestHeaders.Remove(ProfileRoutes.Header);
        client.DefaultRequestHeaders.Add(ProfileRoutes.Header, routes.Revision);
        var repeatNonce = FederationSignatures.NewNonce();
        var repeat = await AskAsync(alphaSigned, repeatNonce).ConfigureAwait(false);
        var unchanged = Verify(repeat, alphaSigned, alphaTicket, alphaKey, repeatNonce, 0);
        var stamp = Read<ProfileRoutes>(unchanged.Offer!.Features, ProfileRoutes.Feature);
        Assert.Null(stamp.Addresses);
        Assert.Null(stamp.Dns);
        Assert.Equal(routes.Updated, stamp.Updated);
        Assert.Equal(routes.Revision, stamp.Revision);
        client.DefaultRequestHeaders.Remove(ProfileRoutes.Header);
        var profile = Read<XrayOfferedProfile>(alphaFeatures, "xrayProfile");
        Assert.Equal("xray-" + first.Id.ToString("D"), profile.Member);
        Assert.Equal([alphaTicket.Fingerprint], profile.Variants);
        var subscription = Read<SubscriptionFeature>(alphaFeatures, FeatureNames.Subscription);
        Assert.EndsWith("/Family_f1?format=xray", subscription.Url, StringComparison.Ordinal);
        Assert.Equal(SubscriptionAnswer.ConfigRevision(firstLink), subscription.ConfigurationRevision);
        Assert.Equal("own", Read<DnsFeature>(alphaFeatures, FeatureNames.Dns).Mode);
        var presets = Read<PresetsFeature>(alphaFeatures, FeatureNames.Presets);
        Assert.True(presets.Only);
        Assert.True(Assert.Single(presets.Lists).ReadOnly);
        Assert.False(alphaFeatures.ContainsKey(FeatureNames.Proxies));
        Assert.DoesNotContain(credential.ToString("D"), JsonSerializer.Serialize(accepted), StringComparison.Ordinal);

        var betaNonce = FederationSignatures.NewNonce();
        var other = await AskAsync(betaSigned, betaNonce).ConfigureAwait(false);
        var offeredBeta = Verify(other, betaSigned, betaTicket, alphaKey, betaNonce, 0);
        Assert.DoesNotContain(FeatureNames.Presets, offeredBeta.Offer!.Features.Keys);
        Assert.DoesNotContain(ClientSettingsSnapshot.Feature, offeredBeta.Offer.Features.Keys);
        client.DefaultRequestHeaders.Remove(ClientSettingsSnapshot.Header);
        Assert.DoesNotContain(FeatureNames.Dns, offeredBeta.Offer.Features.Keys);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Verify(initial, betaSigned, betaTicket, alphaKey, nonce, 0));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Verify(initial, alphaSigned, alphaTicket, alphaKey, betaNonce, 0));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Verify(initial, alphaSigned, alphaTicket, alphaKey, nonce, accepted.Revision + 1));

        var settings = subscriptions.Current;
        subscriptions.Current = settings with { IsEnabled = false };
        var unpublishedExport = await client.GetFromJsonAsync<XrayConfigurationView[]>("/panel/export", ct).ConfigureAwait(false);
        var (unpublishedSigned, unpublishedTicket, unpublishedKey) = ReadTicket(Assert.Single(unpublishedExport![0].Links), signer);
        var unpublishedNonce = FederationSignatures.NewNonce();
        var unpublished = await AskAsync(unpublishedSigned, unpublishedNonce).ConfigureAwait(false);
        Assert.Equal("unpublished", Verify(unpublished, unpublishedSigned, unpublishedTicket, unpublishedKey,
            unpublishedNonce, accepted.Revision).Status);
        client.DefaultRequestHeaders.Add(ProfileRoutes.Header, "v1");
        var ownNonce = FederationSignatures.NewNonce();
        var standalone = await AskAsync(unpublishedSigned, ownNonce).ConfigureAwait(false);
        var authorized = Verify(standalone, unpublishedSigned, unpublishedTicket, unpublishedKey, ownNonce, 0);
        Assert.Equal("offered", authorized.Status);
        Assert.Equal(2, authorized.Offer!.Features.Count);
        Assert.DoesNotContain(FeatureNames.Subscription, authorized.Offer.Features.Keys);
        var network = Read<ProfileRoutes>(authorized.Offer.Features, ProfileRoutes.Feature);
        Assert.Equal(routes, network);
        client.DefaultRequestHeaders.Remove(ProfileRoutes.Header);
        client.DefaultRequestHeaders.Add(ClientSettingsSnapshot.Header, "v1");
        var settingsNonce = FederationSignatures.NewNonce();
        var reply = await AskAsync(unpublishedSigned, settingsNonce).ConfigureAwait(false);
        var isolated = Verify(reply, unpublishedSigned, unpublishedTicket, unpublishedKey, settingsNonce, 0);
        Assert.Equal("offered", isolated.Status);
        Assert.DoesNotContain(FeatureNames.Subscription, isolated.Offer!.Features.Keys);
        Assert.DoesNotContain(ProfileRoutes.Feature, isolated.Offer.Features.Keys);
        var isolatedSettings = Read<ClientSettingsSnapshot>(isolated.Offer.Features, ClientSettingsSnapshot.Feature);
        Assert.Equal(configuration.Sections, isolatedSettings.Sections);
        client.DefaultRequestHeaders.Remove(ClientSettingsSnapshot.Header);
        subscriptions.Current = settings;

        var forged = alphaSigned with { Payload = betaSigned.Payload };
        using var invalid = await client.PostAsJsonAsync(alphaTicket.Address, new XrayHelloRequest(forged, nonce), ct)
            .ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);

        feed.Current = new XraySubscription([], false);
        using var failed = await client.PostAsJsonAsync(alphaTicket.Address, new XrayHelloRequest(alphaSigned, nonce), ct)
            .ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);

        bench.Clock.Now = bench.Clock.Now.AddSeconds(1);
        feed.Current = new XraySubscription([]);
        var absentNonce = FederationSignatures.NewNonce();
        var absent = await AskAsync(alphaSigned, absentNonce).ConfigureAwait(false);
        Assert.Equal("unpublished", Verify(absent, alphaSigned, alphaTicket, alphaKey, absentNonce, accepted.Revision).Status);
        bench.Db.XrayConfigurations.Remove(first);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        bench.Clock.Now = bench.Clock.Now.AddSeconds(1);
        var revokeNonce = FederationSignatures.NewNonce();
        var revoked = await AskAsync(alphaSigned, revokeNonce).ConfigureAwait(false);
        var withdrawal = Verify(revoked, alphaSigned, alphaTicket, alphaKey, revokeNonce, accepted.Revision);
        Assert.Equal("revoked", withdrawal.Status);
        Assert.Null(withdrawal.Offer);

        async Task<FederationSignedMessage> AskAsync(
            FederationSignedMessage ticket,
            string requestNonce,
            HelloSubscriptionProbe? sync = null)
        {
            var request = new XrayHelloRequest(ticket, requestNonce, sync);
            using var response = await client.PostAsJsonAsync(alphaTicket.Address, request, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var answer = await response.Content.ReadFromJsonAsync<FederationSignedMessage>(ct).ConfigureAwait(false);
            return Assert.IsType<FederationSignedMessage>(answer);
        }

        XrayHelloAnswer Verify(
            FederationSignedMessage reply,
            FederationSignedMessage ticket,
            XrayHelloTicket details,
            byte[] key,
            string expectedNonce,
            long minimumRevision)
        {
            var verified = signer.VerifyDocument<XrayHelloAnswer>(reply, key, 512 * 1024);
            Assert.NotNull(verified);
            Assert.Equal("xray-hello-response-v1", verified.Purpose);
            Assert.Equal(ticket.SenderId, verified.Issuer);
            Assert.Equal(ticket.SenderId, reply.SenderId);
            Assert.Equal(details.Node, verified.Node);
            Assert.Equal(details.Profile, verified.Profile);
            Assert.Equal(details.Subscription, verified.Subscription);
            Assert.Equal(details.Fingerprint, verified.Fingerprint);
            Assert.Equal(expectedNonce, verified.Nonce);
            Assert.True(FederationSignatures.Fresh(verified.IssuedAt, bench.Clock.Now));
            Assert.True(verified.Revision >= minimumRevision);
            return verified;
        }
    }

    [Fact]
    public async Task LegacyAndSharedHelloRequireTheSignedPanelPathAndRejectMixedCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        using var certificate = Certificate(bench.Clock.Now);
        var (binding, link, feed) = await SeedAsync(bench, ct).ConfigureAwait(false);
        var rows = new[] { Row(binding, link) };
        var subscriptions = new SubscriptionState { Current = new SubscriptionSettings { IsEnabled = true } };
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var builder = Application(certificate);
        await using var app = Panel(builder, bench, subscriptions, signer, feed, rows);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = Client(app, certificate);
        var exported = await client.GetFromJsonAsync<XrayConfigurationView[]>("/panel/export", ct).ConfigureAwait(false);
        var currentLink = Assert.Single(exported![0].Links);
        var (current, ticket, key) = ReadTicket(currentLink, signer);
        var legacy = new Uri(client.BaseAddress!, "/panel/api/xray/hello");
        var previous = ticket with { Address = legacy.AbsoluteUri };
        var store = new FederationStore(bench.Db);
        var issuer = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var oldLink = XrayHelloLinks.Append(link, issuer, previous);
        var (old, _, _) = ReadTicket(oldLink, signer);
        var nonce = FederationSignatures.NewNonce();
        var request = new XrayHelloRequest(old, nonce);
        using var response = await client.PostAsJsonAsync(legacy, request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var signed = await response.Content.ReadFromJsonAsync<FederationSignedMessage>(ct).ConfigureAwait(false);
        var maxReply = 512 * 1024;
        var answer = signer.VerifyDocument<XrayHelloAnswer>(signed, key, maxReply);
        Assert.NotNull(answer);
        Assert.Equal("offered", answer.Status);
        Assert.Equal(nonce, answer.Nonce);
        Assert.Equal(binding.Id, answer.Profile);
        Assert.Equal(ticket.Fingerprint, answer.Fingerprint);

        await RejectAddressAsync(old, ticket.Address).ConfigureAwait(false);
        await RejectAddressAsync(current, legacy.AbsoluteUri).ConfigureAwait(false);
        await RejectAddressAsync(current, "/api/hello").ConfigureAwait(false);
        await RejectAddressAsync(old, "/api/xray/hello").ConfigureAwait(false);

        var peerFields = new Dictionary<string, object>
        {
            ["key"] = "peer",
            ["time"] = bench.Clock.Now.ToUnixTimeSeconds(),
            ["proof"] = "proof",
            ["says"] = new { iv = "iv", data = "data" },
        };
        foreach (var field in peerFields)
        {
            var mixed = new Dictionary<string, object>
            {
                ["ticket"] = current,
                ["nonce"] = FederationSignatures.NewNonce(),
                [field.Key] = field.Value,
            };
            using var refused = await client.PostAsJsonAsync(ticket.Address, mixed, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }

        async Task RejectAddressAsync(FederationSignedMessage proof, string address)
        {
            var fresh = FederationSignatures.NewNonce();
            var body = new XrayHelloRequest(proof, fresh);
            using var rejected = await client.PostAsJsonAsync(address, body, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
        }
    }

    [Fact]
    public async Task SharedRootAndSingleSlotServeBothHelloProtocolsAndEnforcePanelDomains()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        using var certificate = Certificate(bench.Clock.Now);
        var (binding, link, feed) = await SeedAsync(bench, ct).ConfigureAwait(false);
        var rows = new[] { Row(binding, link) };
        var subscriptions = new SubscriptionState { Current = new SubscriptionSettings { IsEnabled = true } };
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var builder = Application(certificate);
        using var slots = new AnswerSlots(1);
        var share = new ServiceShare();
        builder.Services.AddSingleton(slots).AddSingleton(share).AddSingleton<SpeedTickets>().AddSingleton<ServiceDesk>();
        await using var app = Panel(builder, bench, subscriptions, signer, feed, rows, sharedPort: true);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = Client(app, certificate);
        client.Timeout = TimeSpan.FromSeconds(10);
        var root = client.BaseAddress!;
        var endpoint = new ServiceEndpoint(1, "awg0", false, 0, root.Port, "");
        var endpoints = new[] { endpoint };
        share.Point = new AmneziaGeo.Server.Api.Services.ServicePoint(root.Port, endpoints, "", "");
        var exported = await client.GetFromJsonAsync<XrayConfigurationView[]>("/export", ct).ConfigureAwait(false);
        var currentLink = Assert.Single(exported![0].Links);
        var (proof, ticket, key) = ReadTicket(currentLink, signer);
        var address = new Uri(root, "/api/hello");
        Assert.Equal(address.AbsoluteUri, ticket.Address);

        var nonce = FederationSignatures.NewNonce();
        var request = new XrayHelloRequest(proof, nonce);
        var empty = new { };
        var xray = client.PostAsJsonAsync(address, request, ct);
        var awg = client.PostAsJsonAsync(address, empty, ct);
        var replies = await Task.WhenAll(xray, awg).ConfigureAwait(false);
        using var offered = replies[0];
        using var refused = replies[1];
        Assert.Equal(HttpStatusCode.OK, offered.StatusCode);
        var signed = await offered.Content.ReadFromJsonAsync<FederationSignedMessage>(ct).ConfigureAwait(false);
        var maxReply = 512 * 1024;
        var answer = signer.VerifyDocument<XrayHelloAnswer>(signed, key, maxReply);
        Assert.NotNull(answer);
        Assert.Equal("offered", answer.Status);
        Assert.Equal(nonce, answer.Nonce);
        Assert.Equal(binding.Id, answer.Profile);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var failure = await refused.Content.ReadFromJsonAsync<HelloFailure>(ct).ConfigureAwait(false);
        Assert.Equal("bad-key", failure?.Error);

        var mixed = new { ticket = proof, nonce = FederationSignatures.NewNonce(), key = "peer" };
        using var invalid = await client.PostAsJsonAsync(address, mixed, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var other = new UriBuilder(address) { Host = "outside.example.test" };
        var otherTicket = ticket with { Address = other.Uri.AbsoluteUri };
        var store = new FederationStore(bench.Db);
        var issuer = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var otherProof = FederationSignatures.SignDocument(issuer, otherTicket);
        var otherNonce = FederationSignatures.NewNonce();
        var otherBody = new XrayHelloRequest(otherProof, otherNonce);
        using var foreign = new HttpRequestMessage(HttpMethod.Post, address);
        foreign.Headers.Host = other.Uri.Authority;
        foreign.Content = JsonContent.Create(otherBody);
        using var denied = await client.SendAsync(foreign, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARealMirrorRequiresTheBoundGrantAndReturnsItsAuthorizedView(bool publicOnly)
    {
        var ct = TestContext.Current.CancellationToken;
        using var origin = new Bench();
        using var receiver = new Bench();
        using var certificate = Certificate(receiver.Clock.Now);
        var originStore = new FederationStore(origin.Db);
        var mirrorStore = new FederationStore(receiver.Db);
        var issuer = await originStore.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var mirror = await mirrorStore.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var issuerPublic = signer.ReadPublicKey(FederationSignatures.PublicKey(issuer))!;
        var mirrorPublic = signer.ReadPublicKey(FederationSignatures.PublicKey(mirror))!;
        var protector = new EphemeralDataProtectionProvider();
        var protection = new FederationReplicaProtection(protector,
            NullLogger<FederationReplicaProtection>.Instance);
        var availability = new Available();
        var builder = Application(certificate);
        builder.Services.AddSingleton(mirrorStore).AddSingleton(signer).AddSingleton(protection)
            .AddSingleton<TimeProvider>(receiver.Clock).AddSingleton<IFederationAvailability>(availability);
        await using var app = builder.Build();
        var settings = new SubscriptionSettings { IsEnabled = true };
        FederationXrayHelloSources.Map(app, _ => settings, false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = Client(app, certificate);
        var root = client.BaseAddress!.AbsoluteUri;
        var now = receiver.Clock.Now;
        const string linkId = "fixture-link";
        const string receive = """[{"role":"subscriptions","direction":"receive"}]""";
        const string send = """[{"role":"subscriptions","direction":"send"}]""";
        var outbound = new FederationCredentials(linkId, mirrorPublic);
        var inbound = new FederationCredentials(linkId, issuerPublic);
        Assert.True(await originStore.AddPeerAsync(mirror.ServerId, root, send, now, ct, outbound, publishToClients: true)
            .ConfigureAwait(false));
        Assert.True(await mirrorStore.AddPeerAsync(issuer.ServerId, "https://issuer.example.test/", receive, now, ct, inbound)
            .ConfigureAwait(false));
        Assert.True(await originStore.ReceiveExchangeAsync(mirror.ServerId, linkId, 1, "[]", now, ct).ConfigureAwait(false));
        if (!publicOnly)
        {
            await GrantsOwnershipAsync(originStore, mirror.ServerId).ConfigureAwait(false);
            await GrantsOwnershipAsync(mirrorStore, issuer.ServerId).ConfigureAwait(false);
        }

        var account = new XrayClientEntity
        {
            Id = Guid.NewGuid(), PanelId = "fixture", ProviderEmail = "xray@example.test", Name = "Xray",
            SubscriptionId = "Family_f1", Credential = "protected-credential",
        };
        var profile = Binding(origin.Db, Guid.NewGuid(), account, "bound");
        origin.Db.XrayConfigurations.Add(profile);
        await origin.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var state = await originStore.FindExchangeAsync(mirror.ServerId, ct).ConfigureAwait(false);
        var grants = await originStore.SetXrayGrantsAsync(mirror.ServerId, linkId, state!.Policy.Revision,
            "subscriptions", publicOnly, [account.Id], [], ct).ConfigureAwait(false);
        var grant = Assert.Single(grants!);
        var sources = new FederationXrayHelloSources(originStore, availability);
        var subscription = LinkedProfileAccess.Subscription(issuer.ServerId, account.SubscriptionId);
        var offered = await sources.OfferAsync(issuer, profile, subscription, now, ct).ConfigureAwait(false);
        var source = Assert.Single(offered);
        Assert.Equal(publicOnly ? "public" : "full", source.View);

        var uuid = Guid.NewGuid();
        var link = $"vless://{uuid:D}@xray.example.test:443?type=xhttp&path=%2Fprivate&security=reality";
        var endpoint = ConfigDefaults.Fresh("awg0") with { Id = 15, Host = "vpn.example.test", Address = ["10.0.0.1/24"] };
        var awg = ClientDefaults.Fresh(endpoint.Id, "Legacy") with { Id = 71, Address = ["10.0.0.2/32"] };
        var awgLink = ClientLink.Link(endpoint, awg);
        var sheet = new ClientSheet(awg.Name, endpoint.Name, ClientText.Endpoint(endpoint), "test.conf",
            ClientText.Text(endpoint, awg), awgLink, awg.Id, endpoint.Id);
        var publication = new SubscriptionPublication
        {
            Format = SubscriptionPublication.CurrentFormat, Version = 1, Id = account.SubscriptionId, Configs = [sheet],
            Xray = [new XraySubscriptionMember(profile.Id, account.Name, [link], now.AddMinutes(2))],
            Order = ["71", "xray-" + profile.Id.ToString("D")],
        };
        var hashBytes = RefreshTokenStore.Fingerprint(grant.Token);
        var hash = Base64Url.EncodeToString(hashBytes);
        var document = StandaloneFederationSource.Document(hash, publication, publicOnly)!;
        var encoded = JsonSerializer.Serialize(document, FederationProtocol.Json);
        var body = protection.Protect(hash, encoded);
        var replica = new FederationReplica(hashBytes, body, Extended: true, PublicOnly: publicOnly);
        var nonce = FederationSignatures.NewNonce();
        Assert.True(await mirrorStore.ReceiveReplicasAsync(issuer.ServerId, linkId, 4, now, [replica], ct, true,
            publicVersion: true).ConfigureAwait(false));
        var request = new XrayMirrorRequest(source.Pass, nonce);
        using var response = await client.PostAsJsonAsync(source.Address, request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = await response.Content.ReadFromJsonAsync<FederationSignedMessage>(ct).ConfigureAwait(false);
        var answer = signer.VerifyDocument<XrayMirrorAnswer>(reply, mirrorPublic, 512 * 1024);
        Assert.NotNull(answer);
        Assert.Equal(nonce, answer.Nonce);
        Assert.Equal(4, answer.Revision);
        Assert.Equal(profile.Id, answer.Profile);
        Assert.Equal(subscription, answer.Subscription);
        var json = JsonSerializer.Serialize(answer);
        Assert.DoesNotContain("vpn://", json, StringComparison.Ordinal);
        if (publicOnly)
        {
            Assert.Null(answer.Profiles);
            Assert.Equal(profile.Id, answer.Projection!.Id);
            Assert.DoesNotContain(uuid.ToString("D"), json, StringComparison.Ordinal);
            Assert.DoesNotContain("private", json, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(answer.Projection);
            var original = Assert.Single(answer.Profiles!);
            Assert.Equal(profile.Id, original.Id);
            Assert.Equal(link, Assert.Single(original.Links));
        }

        var pass = signer.VerifyDocument<XrayMirrorPass>(source.Pass, issuerPublic, 2048)!;
        var misbound = pass with { Profile = Guid.NewGuid() };
        var proof = FederationSignatures.SignDocument(issuer, misbound);
        var altered = new XrayMirrorRequest(proof, nonce);
        using var refused = await client.PostAsJsonAsync(source.Address, altered, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);

        Assert.True(await mirrorStore.ReceiveReplicasAsync(issuer.ServerId, linkId, 5, now, [], ct, true,
            publicVersion: true).ConfigureAwait(false));
        Assert.False(await mirrorStore.ReceiveReplicasAsync(issuer.ServerId, linkId, 4, now, [replica], ct, true,
            publicVersion: true).ConfigureAwait(false));
        using var withdrawn = await client.PostAsJsonAsync(source.Address, request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, withdrawn.StatusCode);

        async Task GrantsOwnershipAsync(FederationStore store, Guid peer)
        {
            var exchange = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
            var policy = exchange!.Policy;
            var roles = policy.Roles.Select(role => role with { Own = true }).ToArray();
            var edited = policy with { Roles = roles };
            Assert.True(await store.SetPeerPolicyAsync(peer, linkId, edited, ct).ConfigureAwait(false));
        }
    }

    private static XrayClientEntity Account() => new()
    {
        Id = Guid.NewGuid(), PanelId = "provider", ProviderEmail = "client@example.test", Name = "Client",
        SubscriptionId = "Family_f1", Credential = "newly-protected-credential",
    };

    private static async Task<(XrayConfigurationEntity Binding, string Link, Feed Feed)> SeedAsync(
        Bench bench,
        CancellationToken ct)
    {
        var account = Account();
        var bindingId = Guid.NewGuid();
        var binding = Binding(bench.Db, bindingId, account, "bound");
        bench.Db.XrayConfigurations.Add(binding);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var credential = Guid.NewGuid();
        var link = $"vless://{credential:D}@same.example.test:443?type=xhttp&security=reality#Alpha";
        var member = new XraySubscriptionMember(binding.Id, account.Name, [link]);
        var subscription = new XraySubscription([member]);
        var feed = new Feed { Current = subscription };
        return (binding, link, feed);
    }

    private static WebApplication Panel(
        WebApplicationBuilder builder,
        Bench bench,
        SubscriptionState subscriptions,
        FederationSignatures signer,
        Feed feed,
        XrayConfigurationView[] rows,
        bool sharedPort = false)
    {
        var settings = sharedPort
            ? new PanelSettings { Domains = ["127.0.0.1"] }
            : new PanelSettings { Path = "panel" };
        builder.Services.AddSingleton(bench.Db).AddSingleton(bench.Presets).AddSingleton(bench.Templates)
            .AddSingleton(bench.Geo).AddSingleton(bench.Resolver).AddSingleton<TimeProvider>(bench.Clock)
            .AddSingleton(subscriptions).AddSingleton(signer).AddSingleton(settings).AddSingleton<CertificateSelection>()
            .AddScoped<FederationStore>().AddSingleton<IFederationAvailability, Available>()
            .AddSingleton<IXraySubscriptionSource>(feed).AddSingleton<ClientUpdateState>()
            .AddSingleton<SourcesOffer>().AddSingleton<UpdatesOffer>().AddScoped<XrayHelloOffer>()
            .AddScoped<XrayHelloFeatures>().AddScoped<FederationXrayHelloSources>()
            .AddSingleton<ISubscriptionSetSource>(feed).AddScoped<HelloSubscriptions>();
        builder.Services.AddSingleton<IGeoFileStore>(bench.GeoFiles);
        var app = builder.Build();
        if (sharedPort)
        {
            var caller = IPAddress.Parse("192.0.2.10");
            app.Use((HttpContext context, RequestDelegate next) =>
            {
                context.Connection.RemoteIpAddress = caller;
                return next(context);
            });
            app.UseEndpointServices();
            app.UseAnswerSlots();
        }
        app.UsePanel();
        app.MapGet("/export", async Task<IResult> (HttpContext http) =>
        {
            var result = await XrayHelloLinks.ExportAsync(rows, http, http.RequestAborted).ConfigureAwait(false);
            return Results.Ok(result);
        });
        GeoDelivery.Map(app);
        HelloEndpoint.Map(app);
        return app;
    }

    private static XrayConfigurationEntity Binding(AppDbContext db, Guid id, XrayClientEntity account, string tag)
    {
        var inbound = new XrayInterfaceEntity { Id = Guid.NewGuid(), PanelId = "provider", Name = tag, Tag = tag, Managed = true };
        db.XrayInterfaces.Add(inbound);
        return new XrayConfigurationEntity { Id = id, Client = account, InterfaceId = inbound.Id, Ready = true };
    }

    private static XrayConfigurationView Row(XrayConfigurationEntity binding, string link) =>
        new(binding.Id, binding.Client.Id, binding.InterfaceId, "", binding.Client.Name, binding.Client.SubscriptionId, true, [link]);

    private static bool MatchesLink(string link, XrayHelloTicket ticket) => XrayHelloLinks.Fingerprint(link) == ticket.Fingerprint;

    private static T Read<T>(IReadOnlyDictionary<string, object> features, string feature)
    {
        var element = Assert.IsType<JsonElement>(features[feature]);
        var value = element.Deserialize<T>(FederationProtocol.Json);
        return Assert.IsType<T>(value);
    }

    private static (FederationSignedMessage Signed, XrayHelloTicket Ticket, byte[] Key) ReadTicket(
        string link,
        FederationSignatures signer)
    {
        var uri = new Uri(link);
        var query = QueryHelpers.ParseQuery(uri.Query);
        var encoded = Assert.Single(query[XrayHelloLinks.Parameter]);
        var wrapper = Base64Url.DecodeFromChars(encoded);
        var signed = JsonSerializer.Deserialize<FederationSignedMessage>(wrapper, FederationProtocol.Json)!;
        var payload = Base64Url.DecodeFromChars(signed.Payload);
        var bootstrap = JsonSerializer.Deserialize<XrayHelloTicket>(payload, FederationProtocol.Json)!;
        var key = signer.ReadPublicKey(bootstrap.SigningKey)!;
        var verified = signer.VerifyDocument<XrayHelloTicket>(signed, key, 2048);
        Assert.Equal(bootstrap, verified);
        return (signed, bootstrap, key);
    }

    private static WebApplicationBuilder Application(X509Certificate2 certificate)
    {
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        return builder;
    }

    private static X509Certificate2 Certificate(DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    }

    private static HttpClient Client(WebApplication app, X509Certificate2 certificate)
    {
        var expected = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, peer, _, _) =>
                peer?.GetCertHashString(HashAlgorithmName.SHA256) == expected
        };
        var address = new Uri(Assert.Single(app.Urls));
        return new HttpClient(handler) { BaseAddress = address };
    }

    private sealed class Feed : IXraySubscriptionSource, ISubscriptionSetSource
    {
        public XraySubscription? Current { get; set; }

        public Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct) =>
            Task.FromResult(id == "Family_f1" ? Current : null);

        public async Task<SubscriptionSet?> ReadSetAsync(string id, string host, CancellationToken ct)
        {
            var feed = await ReadXrayAsync(id, ct).ConfigureAwait(false);
            return feed is null ? null : new SubscriptionSet(null, feed);
        }
    }

    private sealed class Available : IFederationAvailability
    {
        public Task<string[]> ReadAsync(CancellationToken ct) => Task.FromResult<string[]>(["subscriptions", "amnezia"]);
    }
}
