using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalAliasFollowsTheIssuerAndAnotherInstallationCannotServeItsFiles()
    {
        const string main = "primary.feed.test";
        const string alias = "regional.feed.test";
        const string hardware = "mirror-fixture";
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-1);
        var end = now.AddDays(1);
        using var root = Issuing.Root("CN=Personal alias authority", now);
        using var leaf = Issuing.Leaf(root, "*.feed.test", start, end);
        using var region = Issuing.Leaf(root, alias, start, end);
        using var first = new Issuing.Place();
        using var second = new Issuing.Place();
        var roots = new X509Certificate2Collection(root);
        using var origin = new Bench(configure: Register);
        using var independent = new Bench(configure: Register);
        var owner = await CreateAsync(origin, 1, ct).ConfigureAwait(false);
        var local = await CreateAsync(independent, 1, ct).ConfigureAwait(false);
        var preset = await AddCatalogPresetAsync(origin, "Office", ct).ConfigureAwait(false);
        await AssignCatalogAsync(origin, ct, preset.Id).ConfigureAwait(false);
        await ConfigureAsync(origin, ct).ConfigureAwait(false);
        var issued = await ReserveDeviceAsync(origin, owner.Id, "Phone", ct).ConfigureAwait(false);
        var regionSlot = await ReserveDeviceAsync(independent, local.Id, "Phone", ct).ConfigureAwait(false);
        var key = NewKey();
        var request = await RequestAsync(origin, issued.Token, hardware, key, ct).ConfigureAwait(false);
        var other = await RequestAsync(independent, regionSlot.Token, hardware, key, ct).ConfigureAwait(false);
        Assert.NotNull(request.DeviceId);
        Assert.NotNull(other.DeviceId);
        var manager = origin.Services.GetRequiredService<PersonalAccessManager>();
        var device = request.DeviceId.Value;
        var approved = await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, approved.Outcome);
        var issuer = origin.Services.GetRequiredService<FederationStore>();
        var identity = await issuer.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var signingKey = FederationSignatures.PublicKey(identity);
        var publicKey = Base64Url.DecodeFromChars(signingKey);
        var log = origin.Services.GetRequiredService<ILogger<FederationSignatures>>();
        var verifier = new FederationSignatures(log);
        var source = ActivatorUtilities.CreateInstance<SubscriptionServer>(origin.Services);
        await using var releaseSource = source.ConfigureAwait(false);
        var peer = ActivatorUtilities.CreateInstance<SubscriptionServer>(independent.Services);
        await using var releasePeer = peer.ConfigureAwait(false);
        var port = FeedPort();
        var settings = SubscriptionDefaults.Settings with
        {
            Separate = true,
            Port = port,
            Listen = ["127.0.0.1"],
            Domains = [main, alias],
            Certificate = Issuing.Write(first.Root, leaf),
            CertificateKey = Path.Combine(first.Root, "privkey.pem"),
        };
        var fault = await source.ApplyAsync(settings, ct).ConfigureAwait(false);
        Assert.Empty(fault);
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(root);
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = ConnectFeedAsync,
            SslOptions = { CertificateChainPolicy = policy },
        };
        using var http = new HttpClient(handler);
        var headers = http.DefaultRequestHeaders;
        headers.ConnectionClose = true;
        headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        headers.Add("X-Hwid", hardware);
        headers.Add("X-AmneziaGeo-Installation", key);
        var primary = new Uri($"https://{main}:{port}/sub/personal/{owner.SubscriptionId:D}?format=mixed");
        var initial = await ReadAsync(primary).ConfigureAwait(false);
        Assert.Equal(2, initial.Mirrors.Count);
        Assert.Equal(primary.AbsoluteUri, initial.Mirrors[0]);
        var mirror = initial.Mirrors[1];
        var alternate = new Uri(mirror);
        Assert.Equal(alias, alternate.Host);
        Assert.Equal(device, initial.Device);
        Assert.Equal(2, initial.Items.Count);
        Assert.NotNull(initial.RoutingCatalog);
        var path = CatalogPath(initial.Items[0], initial.RoutingCatalog.Revision);
        var primaryCatalog = new Uri(primary, path);
        var mirrorCatalog = new Uri(alternate, path);
        var originalBody = await http.GetStringAsync(primaryCatalog, ct).ConfigureAwait(false);
        var digest = SubscriptionAnswer.ConfigRevision(originalBody);
        Assert.Equal(initial.RoutingCatalog.Revision, digest);
        var mirroredBody = await http.GetStringAsync(mirrorCatalog, ct).ConfigureAwait(false);
        Assert.Equal(originalBody, mirroredBody);

        var switched = settings with { Domains = [alias] };
        var changed = await source.ApplyAsync(switched, ct).ConfigureAwait(false);
        Assert.Empty(changed);
        await AssertUnavailableAsync(primary).ConfigureAwait(false);
        await AssertUnavailableAsync(primaryCatalog).ConfigureAwait(false);
        var current = await ReadAsync(alternate).ConfigureAwait(false);
        Assert.Equal(initial.RoutingCatalog, current.RoutingCatalog);
        var promotedBody = await http.GetStringAsync(mirrorCatalog, ct).ConfigureAwait(false);
        Assert.Equal(originalBody, promotedBody);
        Assert.True(current.Version > initial.Version);
        var promoted = Assert.Single(current.Mirrors);
        Assert.Equal(mirror, promoted);
        Assert.Equal(device, current.Device);
        Assert.Equal(initial.Items, current.Items);
        foreach (var item in current.Items)
        {
            Assert.NotNull(item.Url);
            var file = new Uri(alternate, item.Url);
            using var response = await http.GetAsync(file, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var revision = SubscriptionAnswer.ConfigRevision(text);
            Assert.Equal(item.Revision, revision);
        }

        await source.StopAsync(ct).ConfigureAwait(false);
        var replacement = switched with
        {
            Certificate = Issuing.Write(second.Root, region),
            CertificateKey = Path.Combine(second.Root, "privkey.pem"),
        };
        var takeover = await peer.ApplyAsync(replacement, ct).ConfigureAwait(false);
        Assert.Empty(takeover);
        await AssertUnavailableAsync(alternate).ConfigureAwait(false);
        await AssertUnavailableAsync(mirrorCatalog).ConfigureAwait(false);
        foreach (var item in current.Items)
        {
            var file = new Uri(alternate, item.Url);
            await AssertUnavailableAsync(file).ConfigureAwait(false);
        }
        var localAddress = new Uri($"https://{alias}:{port}/sub/personal/{local.SubscriptionId:D}?format=mixed");
        headers.Authorization = new AuthenticationHeaderValue("Bearer", regionSlot.Token);
        using var recognized = await http.GetAsync(localAddress, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, recognized.StatusCode);
        headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.Token);
        var enrolled = await independent.Db.PersonalDevices.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(other.DeviceId, enrolled.Id);

        await peer.StopAsync(ct).ConfigureAwait(false);
        var restarted = await source.ApplyAsync(switched, ct).ConfigureAwait(false);
        Assert.Empty(restarted);
        var resumed = await ReadAsync(alternate).ConfigureAwait(false);
        Assert.Equal(current.Version, resumed.Version);
        Assert.Equal(current.Items, resumed.Items);
        var removed = await manager.SetDeviceAsync(owner.Id, device, false, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, removed.Outcome);
        var revoked = await ReadAsync(alternate).ConfigureAwait(false);
        Assert.True(revoked.Version > resumed.Version);
        Assert.Equal("revoked", revoked.State);
        Assert.Null(revoked.RoutingCatalog);
        await AssertUnavailableAsync(mirrorCatalog).ConfigureAwait(false);
        Assert.Empty(revoked.Items);
        Assert.Equal(2, revoked.Revoked.Count);
        foreach (var item in current.Items)
        {
            var file = new Uri(alternate, item.Url);
            await AssertUnavailableAsync(file).ConfigureAwait(false);
            Assert.Contains(revoked.Revoked, one => one.Id == item.Id && one.Generation >= item.Generation);
        }

        void Register(IServiceCollection services)
        {
            Services(services);
            services.AddPersonalFeed();
            services.AddSingleton<SubscriptionChanges>();
            services.AddSingleton<SubscriptionState>();
            services.AddSingleton(PanelDefaults.Settings);
            services.AddSingleton<WebOptions>();
            var verdicts = new CertificateVerdicts(roots: roots);
            services.AddSingleton(verdicts);
            services.AddSingleton<SubscriptionCertificates>();
        }

        async Task<PersonalManifest> ReadAsync(Uri url)
        {
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var signed = JsonSerializer.Deserialize<FederationSignedMessage>(body, FederationProtocol.Json);
            Assert.NotNull(signed);
            var value = verifier.VerifyDocument<PersonalManifest>(signed, publicKey, FederationSignatures.MaxPayloadBytes);
            Assert.NotNull(value);
            Assert.Equal(identity.ServerId, value.Issuer);
            Assert.Equal(signingKey, value.SigningKey);
            Assert.Equal(owner.SubscriptionId, value.Subscription);
            return value;
        }

        async Task AssertUnavailableAsync(Uri url)
        {
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            Assert.Empty(bytes);
        }
    }
}
#pragma warning restore xUnit1030
