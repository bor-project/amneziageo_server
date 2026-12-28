using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Diagnostics;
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

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalHttpsFeedSignsAdmissionAndAdvertisesOnlyCertifiedMirrors()
    {
        const string publisher = "primary.feed.test";
        const string mirror = "alias.feed.test";
        const string hardware = "fixture-hardware-1270";
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-1);
        var end = now.AddDays(1);
        using var place = new Issuing.Place();
        using var root = Issuing.Root("CN=Personal feed test authority", now);
        using var leaf = Issuing.Leaf(root, "*.feed.test", start, end);
        var panel = PanelDefaults.Settings;
        var options = new WebOptions();
        var state = new SubscriptionState();
        var roots = new X509Certificate2Collection(root);
        var verdicts = new CertificateVerdicts(roots: roots);
        using var journal = new PanelJournal(4096, TimeProvider.System);
        using var bench = new Bench(configure: Register);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var store = bench.Services.GetRequiredService<FederationStore>();
        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var signingKey = FederationSignatures.PublicKey(identity);
        var key = Base64Url.DecodeFromChars(signingKey);
        var verifierLog = bench.Services.GetRequiredService<ILogger<FederationSignatures>>();
        var verifier = new FederationSignatures(verifierLog);
        var certificates = bench.Services.GetRequiredService<SubscriptionCertificates>();
        var logger = bench.Services.GetRequiredService<ILogger<SubscriptionServer>>();
        var server = new SubscriptionServer(bench.Scopes, state, panel, options, logger, certificates: certificates);
        await using var disposal = server.ConfigureAwait(false);
        var port = FeedPort();
        var settings = SubscriptionDefaults.Settings with
        {
            Separate = true,
            Port = port,
            Listen = ["127.0.0.1"],
            Domains = [publisher, mirror, "no-cert.other.test"],
            Certificate = Issuing.Write(place.Root, leaf),
            CertificateKey = Path.Combine(place.Root, "privkey.pem"),
        };
        var fault = await server.ApplyAsync(settings, ct).ConfigureAwait(false);
        Assert.Empty(fault);

        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(root);
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = ConnectFeedAsync,
            SslOptions = { CertificateChainPolicy = policy },
        };
        using var http = new HttpClient(handler);
        var installation = NewKey();
        var bytes = Encoding.UTF8.GetBytes("Ноутбук");
        var name = Base64Url.EncodeToString(bytes);
        var headers = http.DefaultRequestHeaders;
        headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
        headers.Add("X-Hwid", hardware);
        headers.Add("X-AmneziaGeo-Device-Name", name);
        headers.Add("X-AmneziaGeo-Installation", installation);
        var path = $"/sub/personal/{owner.SubscriptionId:D}?format=mixed";
        var foreign = $"https://unlisted.feed.test:{port}{path}";
        using var refused = await http.GetAsync(foreign, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        var registered = await bench.Db.PersonalDevices.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(registered);

        var primary = $"https://{publisher}:{port}{path}";
        var invitations = bench.Services.GetRequiredService<PersonalSubscriptionLinks>();
        var invitation = await invitations.InvitationAsync(owner.Id, publisher, ct).ConfigureAwait(false);
        var expectedLink = $"{primary}#ag2.{identity.ServerId:D}.{signingKey}.{owner.Token}";
        Assert.True(expectedLink == invitation);
        var (pending, first) = await GetManifestAsync(primary).ConfigureAwait(false);
        Assert.Equal("pending", pending.State);
        Assert.Empty(pending.Items);
        Assert.Empty(pending.Mirrors);
        var device = await bench.Db.PersonalDevices.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal("Ноутбук", device.Name);
        Assert.Equal(device.Id, pending.Device);

        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var decision = await manager.SetDeviceAsync(owner.Id, pending.Device, true, ct).ConfigureAwait(false);
        Assert.Equal(AccessOutcome.Accepted, decision.Outcome);
        headers.Remove("X-AmneziaGeo-Device-Name");
        var (allowed, current) = await GetManifestAsync(primary).ConfigureAwait(false);
        Assert.Equal("allowed", allowed.State);
        Assert.Equal(2, allowed.Items.Count);
        var stable = await invitations.InvitationAsync(owner.Id, publisher, ct).ConfigureAwait(false);
        Assert.True(stable == invitation);
        Assert.Equal(pending.Device, allowed.Device);
        Assert.True(allowed.Version > pending.Version);
        Assert.NotEqual(first, current);
        Assert.Equal(2, allowed.Mirrors.Count);
        Assert.Equal(primary, allowed.Mirrors[0]);
        var alias = allowed.Mirrors[1];
        var expected = $"https://{mirror}:{port}{path}";
        Assert.Equal(expected, alias);
        var (synced, duplicate) = await GetManifestAsync(alias).ConfigureAwait(false);
        Assert.Equal(current, duplicate);
        Assert.Equal(allowed.Version, synced.Version);
        Assert.Equal(allowed.Device, synced.Device);
        var origin = new Uri(alias);
        foreach (var item in synced.Items)
        {
            Assert.NotNull(item.Url);
            var file = new Uri(origin, item.Url);
            using var download = await http.GetAsync(file, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            var content = await download.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var digest = SubscriptionAnswer.ConfigRevision(content);
            Assert.Equal(item.Revision, digest);
        }

        var confirm = $"https://{publisher}:{port}/sub/personal/{owner.SubscriptionId:D}/applied?format=mixed";
        using var report = new HttpRequestMessage(HttpMethod.Post, confirm);
        report.Headers.IfMatch.Add(current);
        var number = allowed.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
        report.Headers.Add("X-AmneziaGeo-Version", number);
        using var applied = await http.SendAsync(report, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, applied.StatusCode);
        headers.IfNoneMatch.Add(current);
        using var cached = await http.GetAsync(alias, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
        await manager.SetPublishedAsync(owner.Id, false, ct).ConfigureAwait(false);
        var paused = await invitations.InvitationAsync(owner.Id, publisher, ct).ConfigureAwait(false);
        Assert.Null(paused);

        var entries = journal.Latest();
        Assert.Contains(entries, e => e.Category.EndsWith(nameof(SubscriptionServer), StringComparison.Ordinal));
        var secrets = new[] { owner.Token, hardware, installation };
        var leaked = entries.Any(e => secrets.Any(secret => e.Message.Contains(secret, StringComparison.Ordinal)
            || e.Fault.Contains(secret, StringComparison.Ordinal)));
        Assert.False(leaked);

        void Register(IServiceCollection services)
        {
            Services(services);
            services.AddPersonalFeed();
            services.AddSingleton<SubscriptionChanges>();
            services.AddSingleton<ILoggerProvider>(journal);
            services.AddSingleton(state);
            services.AddSingleton(panel);
            services.AddSingleton(options);
            services.AddSingleton(verdicts);
            services.AddSingleton<SubscriptionCertificates>();
        }

        async Task<(PersonalManifest Manifest, EntityTagHeaderValue Tag)> GetManifestAsync(string url)
        {
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var tag = response.Headers.ETag;
            Assert.NotNull(tag);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var signed = JsonSerializer.Deserialize<FederationSignedMessage>(body, FederationProtocol.Json);
            Assert.NotNull(signed);
            Assert.Equal(identity.ServerId, signed.SenderId);
            var value = verifier.VerifyDocument<PersonalManifest>(signed, key, FederationSignatures.MaxPayloadBytes);
            Assert.NotNull(value);
            Assert.Equal(PersonalManifest.Usage, value.Purpose);
            Assert.Equal(2, value.Format);
            Assert.Equal(identity.ServerId, value.Issuer);
            Assert.Equal(signingKey, value.SigningKey);
            Assert.Equal(owner.SubscriptionId, value.Subscription);
            return (value, tag);
        }
    }

    private static int FeedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        return endpoint.Port;
    }

    private static async ValueTask<Stream> ConnectFeedAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var connected = false;
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            connected = true;
            return stream;
        }
        finally
        {
            if (!connected)
            {
                socket.Dispose();
            }
        }
    }
}
