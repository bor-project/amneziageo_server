using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class FederationSubscriptionDeliveryTests
{
    private const string Link = "subscriptions-link";
    private const string Token = "abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG";
    private static readonly string Hash = Base64Url.EncodeToString(RefreshTokenStore.Fingerprint(Token));

    [Theory]
    [InlineData(true, false, 3)]
    [InlineData(true, true, 3)]
    [InlineData(false, false, 3)]
    [InlineData(false, true, 3)]
    [InlineData(true, false, 4)]
    [InlineData(true, true, 4)]
    [InlineData(false, false, 4)]
    [InlineData(false, true, 4)]
    [InlineData(true, true, 5)]
    [InlineData(false, true, 5)]
    [InlineData(true, true, 6)]
    [InlineData(false, true, 6)]
    public async Task OnlyOwnersReceiveNativeFeedsAndMembersStayBoundAcrossSnapshots(
        bool publicOnly,
        bool group,
        int version)
    {
        var ct = TestContext.Current.CancellationToken;
        var endpoint = ConfigDefaults.Fresh("awg0") with { Id = 7, Host = "vpn.example", Address = ["10.0.0.1/24"] };
        var first = Sheet(81, "10.0.0.8/32");
        var second = Sheet(22, "10.0.0.9/32");
        var now = DateTimeOffset.UtcNow;
        var clock = new Clock(now);
        var xray = version >= FederationReplicaSync.XrayVersion;
        var memberId = Guid.NewGuid();
        var credential = Guid.NewGuid();
        var publicKey = new string('A', 43);
        var link = $"vless://{credential:D}@vpn.example:443?type=xhttp&security=reality&path=%2Fprivate&sid=abc123&sni=front.example&pbk={publicKey}";
        var additional = SubscriptionPublicationsTests.AllProtocols();
        var profiles = new XraySubscriptionMember(memberId, "Xray", [link, .. additional.Links]);
        var expectedLinks = string.Join('\n', profiles.Links);
        var expires = now.AddMinutes(1);
        var original = new SubscriptionPublication
        {
            Id = "Family_f1", Version = 1, Configs = group ? [first, second] : [first],
            Format = xray ? SubscriptionPublication.CurrentFormat : SubscriptionPublication.LegacyFormat,
            Xray = xray ? [profiles with { ExpiresAt = expires }] : null,
            Order = xray ? [$"xray-{memberId:D}", "81", "22"] : null,
        };
        var view = StandaloneFederationSource.Document(Hash, original, publicOnly)!;
        const string routed = "mixed&routing=v1";
        var withRouting = version == FederationReplicaSync.RoutingVersion;
        var catalogQuery = default(string);
        if (withRouting)
        {
            var snapshot = SampleRouting(memberId);
            var unfiltered = view with { Routing = snapshot };
            var invalid = new[] { unfiltered };
            var accepted = FederationReplicaSync.ValidDocuments(invalid, version);
            Assert.False(accepted);
            var enriched = FederationXrayReplica.WithRouting(view, snapshot);
            if (publicOnly)
            {
                Assert.Null(enriched.Routing);
            }
            else
            {
                Assert.NotNull(enriched.Routing);
                Assert.Equal(2, enriched.Routing.Profiles.Length);
                Assert.Equal(2, enriched.Routing.Presets.Length);
                var copies = new[] { enriched };
                var legacy = FederationReplicaSync.ValidDocuments(copies, FederationReplicaSync.XrayVersion);
                Assert.False(legacy);
                var padding = new string('a', FederationReplicaSync.MaxDocumentBytes);
                var items = new[] { new { name = padding } };
                var source = new { items };
                var oversized = snapshot with { Sources = JsonSerializer.SerializeToElement(source) };
                var basic = FederationXrayReplica.WithRouting(view, oversized);
                Assert.Null(basic.Routing);
            }
            view = enriched;
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var issuer = new FederationSigningIdentity(Guid.NewGuid(), key.ExportPkcs8PrivateKey());
        var database = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=false;Foreign Keys=True";
        using var connection = new SqliteConnection(database);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var receiver = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        Assert.True(await store.AddPeerAsync(issuer.ServerId, "https://issuer.example/",
            """[{"role":"subscriptions","direction":"receive"}]""", now, ct,
            new FederationCredentials(Link, key.ExportSubjectPublicKeyInfo())).ConfigureAwait(false));
        var protection = new FederationReplicaProtection(new EphemeralDataProtectionProvider(),
            NullLogger<FederationReplicaProtection>.Instance);
        var local = new Receiver();
        var changes = new LinkedProfileChanges();
        using var services = new ServiceCollection().AddLogging().AddSingleton<IFederationAvailability>(local)
            .AddDbContext<AppDbContext>(options => options.UseSqlite(database)).AddScoped<FederationStore>()
            .AddSingleton(protection).AddSingleton<TimeProvider>(clock).BuildServiceProvider();
        var sync = new FederationReplicaSync(store, null!, new FederationSignatures(NullLogger<FederationSignatures>.Instance),
            local, protection, clock, NullLogger<FederationReplicaSync>.Instance, local, changes);
        var settings = new SubscriptionSettings { IsEnabled = true };

        var full = StandaloneFederationSource.Document(Hash, original, publicOnly: false)!;
        Assert.Equal(403, await ApplyAsync(1, [full]).ConfigureAwait(false));
        if (!publicOnly)
        {
            await OwnershipAsync(true).ConfigureAwait(false);
        }
        else
        {
            var profile = view.PublicProfiles![0];
            var malformed = profile with { Proof = FederationSignatures.SignDocument(issuer, new { original = first.Link }) };
            Assert.Equal(403, await ApplyAsync(1, [view with { PublicProfiles = [malformed] }]).ConfigureAwait(false));
            if (xray)
            {
                Assert.Equal(403, await ApplyAsync(1, [view with { Xray = full.Xray }]).ConfigureAwait(false));
            }
        }

        Assert.Equal(200, await ApplyAsync(1, [view]).ConfigureAwait(false));
        await store.RecordExchangeAttemptAsync(issuer.ServerId, Link, now, "unavailable", ct).ConfigureAwait(false);
        var answer = await ReadAsync(publicOnly).ConfigureAwait(false);
        if (withRouting && !publicOnly)
        {
            var index = await ReadAsync(false, format: routed).ConfigureAwait(false);
            Assert.Equal(200, index.Status);
            using var json = JsonDocument.Parse(index.Body);
            var entries = json.RootElement.GetProperty("items");
            var xrayRoute = entries[0].GetProperty("routes");
            var awgRoute = entries[1].GetProperty("routes");
            var xrayStamp = xrayRoute.GetProperty("revision").GetString();
            var awgStamp = awgRoute.GetProperty("revision").GetString();
            var xrayQuery = $"{routed}&part=routes&revision={xrayStamp}";
            var awgQuery = $"{routed}&part=routes&revision={awgStamp}";
            var addresses = await ReadAsync(false, first.MemberId, awgQuery).ConfigureAwait(false);
            Assert.Equal(200, addresses.Status);
            Assert.Contains("192.0.2.1", addresses.Body);
            Assert.DoesNotContain("198.51.100.1", addresses.Body);
            var outdated = await ReadAsync(false, first.MemberId, xrayQuery).ConfigureAwait(false);
            Assert.Equal(412, outdated.Status);
            var foreign = await ReadAsync(false, 999, awgQuery).ConfigureAwait(false);
            Assert.Equal(404, foreign.Status);
            var active = await ReadAsync(false, format: xrayQuery, xrayId: memberId).ConfigureAwait(false);
            Assert.Equal(200, active.Status);
            Assert.Contains("198.51.100.1", active.Body);
            var unchanged = await ReadAsync(false, first.MemberId, awgQuery, cached: addresses.Revision).ConfigureAwait(false);
            Assert.Equal(304, unchanged.Status);
            var catalog = json.RootElement.GetProperty("routingCatalog");
            var revision = catalog.GetProperty("revision").GetString();
            catalogQuery = $"{routed}&part=catalog&revision={revision}";
            var lists = await ReadAsync(false, format: catalogQuery).ConfigureAwait(false);
            Assert.Equal(200, lists.Status);
            Assert.Contains("xray-list", lists.Body);
            Assert.DoesNotContain("unpublished-list", lists.Body);
            var digest = SubscriptionAnswer.ConfigRevision(lists.Body);
            Assert.Equal(revision, digest);
            clock.Now = expires;
            var expiredProfile = await ReadAsync(false, format: xrayQuery, xrayId: memberId).ConfigureAwait(false);
            Assert.Equal(404, expiredProfile.Status);
            var expiredCatalog = await ReadAsync(false, format: catalogQuery).ConfigureAwait(false);
            Assert.Equal(412, expiredCatalog.Status);
            clock.Now = now;
        }
        else if (withRouting)
        {
            var denied = await ReadAsync(true, format: routed).ConfigureAwait(false);
            Assert.Equal(404, denied.Status);
        }
        Assert.Equal(200, answer.Status);
        Assert.NotEmpty(answer.Revision);
        Assert.Equal(404, (await ReadAsync(!publicOnly).ConfigureAwait(false)).Status);
        Assert.Equal(404, (await ReadAsync(publicOnly, 999).ConfigureAwait(false)).Status);
        if (xray)
        {
            Assert.False(FederationReplicaSync.ValidDocuments([view], FederationReplicaSync.BoundVersion));
            var old = StandaloneFederationSource.Document(Hash, original, publicOnly, FederationReplicaSync.BoundVersion)!;
            Assert.False(old.IsXrayFormat);
            Assert.True(FederationReplicaSync.ValidDocuments([old], FederationReplicaSync.BoundVersion));
            var native = await ReadAsync(false, format: "xray").ConfigureAwait(false);
            if (publicOnly)
            {
                Assert.Equal(404, native.Status);
                var projection = JsonSerializer.Deserialize<FederationPublicAnswer>(answer.Body, FederationProtocol.Json)!;
                Assert.Equal(original.Order, projection.Order);
                var xrayProfile = Assert.Single(projection.Xray!);
                Assert.Equal(memberId, xrayProfile.Id);
                var endpointAddress = new FederationXrayAddress("vpn.example", 443, "xhttp", "reality");
                Assert.Contains(endpointAddress, xrayProfile.Addresses);
                var hosts = xrayProfile.Addresses.Select(item => item.Host).Order().ToArray();
                Assert.Equal(["first.example", "second.example", "third.example", "vpn.example"], hosts);
                Assert.DoesNotContain("vmess://", answer.Body);
                Assert.DoesNotContain("trojan://", answer.Body);
                Assert.DoesNotContain(publicKey, answer.Body);
                Assert.DoesNotContain(credential.ToString("D"), answer.Body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("private", answer.Body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("abc123", answer.Body, StringComparison.Ordinal);
                var member = await ReadAsync(true, xrayId: memberId).ConfigureAwait(false);
                Assert.Equal(200, member.Status);
                Assert.Empty(JsonSerializer.Deserialize<FederationPublicAnswer>(member.Body, FederationProtocol.Json)!.Profiles);
            }
            else
            {
                Assert.Equal(200, native.Status);
                var data = Convert.FromBase64String(native.Body);
                var decoded = Encoding.UTF8.GetString(data);
                Assert.Equal(expectedLinks, decoded);
                var plain = await ReadAsync(false, format: "xray-plain").ConfigureAwait(false);
                Assert.Equal(expectedLinks, plain.Body);
                var mixed = await ReadAsync(false, format: "mixed").ConfigureAwait(false);
                using var manifest = JsonDocument.Parse(mixed.Body);
                var items = manifest.RootElement.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(["xray", "awg", "awg"], items.Select(item => item.GetProperty("protocol").GetString()));
                Assert.Equal($"xray-{memberId:D}", items[0].GetProperty("id").GetString());
                Assert.DoesNotContain(credential.ToString("D"), mixed.Body, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var format in new[] { "xray-json", "mihomo", "clash" })
            {
                var collection = await ReadAsync(false, format: format).ConfigureAwait(false);
                var direct = await ReadAsync(false, format: format, xrayId: memberId).ConfigureAwait(false);
                var status = publicOnly ? 404 : 200;
                Assert.Equal(status, collection.Status);
                Assert.Equal(status, direct.Status);
                Assert.Equal(collection.Body, direct.Body);
                if (!publicOnly)
                {
                    Assert.Contains("vpn.example", collection.Body);
                    Assert.Contains("second.example", collection.Body);
                    Assert.Contains("third.example", collection.Body);
                    var conditional = await ReadAsync(false, format: format, cached: collection.Revision).ConfigureAwait(false);
                    Assert.Equal(304, conditional.Status);
                    Assert.Empty(conditional.Body);
                    var cachedMember = await ReadAsync(false, format: format, xrayId: memberId, cached: direct.Revision)
                        .ConfigureAwait(false);
                    Assert.Equal(304, cachedMember.Status);
                    Assert.Empty(cachedMember.Body);
                }
            }
            clock.Now = now.AddMinutes(1);
            var stale = await ReadAsync(false, format: "xray-json", cached: "*").ConfigureAwait(false);
            Assert.Equal(404, stale.Status);
            Assert.Equal(404, (await ReadAsync(false, format: "xray").ConfigureAwait(false)).Status);
            if (publicOnly)
            {
                var expired = await ReadAsync(true).ConfigureAwait(false);
                Assert.DoesNotContain(memberId.ToString("D"), expired.Body, StringComparison.OrdinalIgnoreCase);
            }
            clock.Now = now;
        }
        var one = await ReadAsync(publicOnly, first.MemberId).ConfigureAwait(false);
        Assert.Equal(200, one.Status);
        if (publicOnly)
        {
            Assert.Equal(group ? new long[] { 81, 22 } : [81], Ids(answer.Body));
            Assert.Equal([81L], Ids(one.Body));
            Assert.DoesNotContain("private", answer.Body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("vpn://", answer.Body, StringComparison.Ordinal);
            Assert.DoesNotContain(original.Id, answer.Body, StringComparison.Ordinal);
            Assert.Equal(404, (await ReadAsync(false, first.MemberId).ConfigureAwait(false)).Status);
            Assert.Equal(0, await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM FederationReplicas")
                .SingleAsync(ct).ConfigureAwait(false));
        }
        else
        {
            Assert.Equal(first.Link, one.Body);
            Assert.Equal(string.Join('\n', original.Configs.Select(item => item.Link)),
                Encoding.UTF8.GetString(Convert.FromBase64String(answer.Body)));
        }

        var head = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
        head.Request.Scheme = "https";
        head.Request.Method = HttpMethods.Head;
        head.Request.Headers.IfNoneMatch = answer.Revision;
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var pending = FederationReplicaDelivery.WatchSubscriptionAsync(head, Token, scopes, changes, () => settings);
        if (!publicOnly)
        {
            Assert.False(pending.IsCompleted);
        }

        var next = original with
        {
            Version = 2, Configs = group ? [second, first] : [second],
            Order = xray ? ["22", $"xray-{memberId:D}", "81"] : null,
        };
        Assert.Equal(200, await ApplyAsync(2, [StandaloneFederationSource.Document(Hash, next, publicOnly)!]).ConfigureAwait(false));
        var timeout = TimeSpan.FromSeconds(5);
        await pending.WaitAsync(timeout, ct).ConfigureAwait(false);
        var expectedStatus = publicOnly ? 404 : 200;
        Assert.Equal(expectedStatus, head.Response.StatusCode);
        Assert.Equal(409, await ApplyAsync(1, [view]).ConfigureAwait(false));
        var updated = await ReadAsync(publicOnly).ConfigureAwait(false);
        var expectedRevision = publicOnly ? string.Empty : updated.Revision;
        Assert.Equal(expectedRevision, head.Response.Headers.ETag.ToString());
        Assert.NotEqual(answer.Revision, updated.Revision);
        Assert.Equal(group ? 200 : 404, (await ReadAsync(publicOnly, first.MemberId).ConfigureAwait(false)).Status);
        await store.RecordExchangeAttemptAsync(issuer.ServerId, Link, now, "unauthorized", ct).ConfigureAwait(false);
        if (catalogQuery is not null)
        {
            var denied = await ReadAsync(false, format: catalogQuery).ConfigureAwait(false);
            Assert.Equal(404, denied.Status);
            Assert.Empty(denied.Body);
        }
        Assert.Equal(404, (await ReadAsync(publicOnly).ConfigureAwait(false)).Status);
        Assert.Equal(404, (await ReadAsync(publicOnly, second.MemberId).ConfigureAwait(false)).Status);
        Assert.True(await store.ReceiveExchangeAsync(issuer.ServerId, Link, 1, "[]", now, ct).ConfigureAwait(false));
        if (publicOnly)
        {
            Assert.Equal(group ? new long[] { 22, 81 } : [22], Ids(updated.Body));
        }
        else
        {
            Assert.Equal(second.Link, (await ReadAsync(false, second.MemberId).ConfigureAwait(false)).Body);
            await OwnershipAsync(false).ConfigureAwait(false);
            Assert.Equal(404, (await ReadAsync(false).ConfigureAwait(false)).Status);
        }

        Assert.Equal(200, await ApplyAsync(3, []).ConfigureAwait(false));
        Assert.Equal(404, (await ReadAsync(publicOnly).ConfigureAwait(false)).Status);
        Assert.Equal(404, (await ReadAsync(publicOnly, second.MemberId).ConfigureAwait(false)).Status);

        ClientSheet Sheet(long id, string address)
        {
            var client = ClientDefaults.Fresh(endpoint.Id, "client") with { Id = id, Address = [address] };
            return new ClientSheet(client.Name, endpoint.Name, ClientText.Endpoint(endpoint), "test.conf",
                ClientText.Text(endpoint, client), ClientLink.Link(endpoint, client), client.Id, endpoint.Id);
        }

        static long[] Ids(string json)
        {
            var body = JsonSerializer.Deserialize<FederationPublicAnswer>(json, FederationProtocol.Json)!;
            Assert.Equal("public", body.View);
            Assert.Equal("subscriptions", body.Role);
            return [.. body.Profiles.Select(item => item.MemberId)];
        }

        async Task OwnershipAsync(bool own)
        {
            var policy = (await store.FindExchangeAsync(issuer.ServerId, ct).ConfigureAwait(false))!.Policy;
            Assert.True(await store.SetPeerPolicyAsync(issuer.ServerId, Link,
                policy with { Roles = [policy.Roles[0] with { Own = own }] }, ct).ConfigureAwait(false));
        }

        async Task<int> ApplyAsync(long revision, FederationReplicaDocument[] copies)
        {
            var nonce = FederationSignatures.NewNonce();
            var message = new FederationReplicaMessage(version, issuer.ServerId, receiver, Link, revision, now, nonce, null, copies);
            var signed = FederationSignatures.SignDocument(issuer, message);
            var result = await sync.AcceptAsync(signed, ct, version).ConfigureAwait(false);
            return result.Status;
        }

        async Task<(int Status, string Body, string Revision)> ReadAsync(
            bool partial,
            long? id = null,
            string? format = null,
            Guid? xrayId = null,
            string? cached = null)
        {
            using var output = new MemoryStream();
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Scheme = "https";
            http.Request.Method = cached is null ? "GET" : "HEAD";
            if (cached is not null)
            {
                http.Request.Headers.IfNoneMatch = cached;
            }
            http.Request.Path = "/api/federation/subscriptions/" + Token;
            if (format is not null)
            {
                http.Request.QueryString = new QueryString("?format=" + format);
            }
            http.Response.Body = output;
            if (partial)
            {
                await FederationReplicaDelivery.WritePublicAsync(http, Token, store, protection, settings,
                    clock, "subscriptions", ct, id, xrayId).ConfigureAwait(false);
            }
            else if (xrayId is not null)
            {
                await FederationReplicaDelivery.WriteXrayConfigAsync(http, Token, xrayId, store, protection, settings,
                    clock, "subscriptions", ct).ConfigureAwait(false);
            }
            else if (cached is not null && id is null)
            {
                var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
                await FederationReplicaDelivery.WatchSubscriptionAsync(http, Token, scopeFactory, changes, () => settings)
                    .ConfigureAwait(false);
            }
            else if (id is null)
            {
                await FederationReplicaDelivery.WriteSubscriptionAsync(http, Token, store, protection, settings,
                    clock, ct).ConfigureAwait(false);
            }
            else
            {
                await FederationReplicaDelivery.WriteConfigAsync(http, Token, id, store, protection, settings,
                    clock, ct, "subscriptions").ConfigureAwait(false);
            }

            return (http.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()), http.Response.Headers.ETag.ToString());
        }
    }

    private static MixedRoutingSnapshot SampleRouting(Guid member)
    {
        var awg = new MixedRouteData(true, ["192.0.2.0/24"], ["192.0.2.1"], false, []);
        var xray = new MixedRouteData(false, ["198.51.100.0/24"], ["198.51.100.1"], false, []);
        var xrayId = $"xray-{member:D}";
        var profiles = new[]
        {
            new MixedProfileData("81", awg, ["awg-list"], true),
            new MixedProfileData(xrayId, xray, ["xray-list"], false),
            new MixedProfileData("999", null, ["unpublished-list"], false)
        };
        var labels = new[] { "awg-list", "xray-list", "unpublished-list" };
        var presets = labels.Select(id => new { id }).Select(item => JsonSerializer.SerializeToElement(item)).ToArray();
        return new MixedRoutingSnapshot(profiles, presets, null);
    }

    private sealed class Receiver : IFederationAvailability, IFederationReplicaSource
    {
        public Task<string[]> ReadAsync(CancellationToken ct) => Task.FromResult<string[]>(["subscriptions"]);

        public Task<FederationReplicaDocument[]> BuildAsync(FederationExchangeState state, int version, CancellationToken ct) =>
            Task.FromResult<FederationReplicaDocument[]>([]);
    }
}
