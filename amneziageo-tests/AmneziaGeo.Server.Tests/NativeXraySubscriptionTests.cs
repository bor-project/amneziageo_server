using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Traffic;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed partial class NativeXraySubscriptionTests
{
    [Fact]
    public void StalePolicyCannotUndoFirstUseOrAPreviousSave()
    {
        var state = new NativeXrayState();
        var inbound = Add(state, 1, "first", 0);
        var client = Assert.Single(state.Clients);
        var identity = new XrayClientIdentity(state.PanelId, client.Email, client.Credential);
        var targets = new Dictionary<int, string> { [1] = inbound.Tag };
        var policy = client.Policy with { ExpiryTime = -5000 };
        state.Clients[0] = client with { Policy = policy };
        var snapshot = NativeXrayInbounds.Snapshot(state, state.Inbounds[0]);
        var member = XrayClientState.Member(snapshot, client.Email);
        var original = XrayClientState.Policy(member);
        var revision = XrayClientState.Revision(original);
        var context = new DefaultHttpContext();
        var legacy = XrayEndpoints.PolicyRevision(context.Request);
        Assert.Null(legacy);
        context.Request.Headers.IfMatch = $"\"{revision}\"";
        var expected = XrayEndpoints.PolicyRevision(context.Request);
        Assert.Equal(revision, expected);

        var counters = new Dictionary<string, long> { ["user>>>first>>>traffic>>>uplink"] = 10 };
        var usage = new NativeXrayUsage(counters, []);
        usage.Update(state, NativeXrayUsage.Empty, 10000);
        var edit = original with { Group = "new" };
        var rejected = NativeXrayClients.SetPolicy(state, identity, edit, targets, expected);
        Assert.Equal("xray-revision", rejected.Code);
        var active = state.Clients[0].Policy;
        Assert.Equal(15000, active.ExpiryTime);
        Assert.Equal("test", active.Group);
        var latest = XrayClientState.Revision(active);
        var merged = active with { Group = "new" };
        var saved = NativeXrayClients.SetPolicy(state, identity, merged, targets, latest);
        Assert.Equal(XrayChangeState.Recorded, saved.State);
        var conflicting = active with { TrafficLimit = 1024 };
        var second = NativeXrayClients.SetPolicy(state, identity, conflicting, targets, latest);
        Assert.Equal("xray-revision", second.Code);
        Assert.Equal("new", state.Clients[0].Policy.Group);
        Assert.Equal(15000, state.Clients[0].Policy.ExpiryTime);
        Assert.Equal(10, state.Clients[0].Upload);
    }

    [Fact]
    public void PreservesAccessAcrossPolicyChangesAndReattachmentUntilExplicitReset()
    {
        var state = new NativeXrayState();
        var inbound = Add(state, 1, "first", 0);
        var client = Assert.Single(state.Clients);
        var identity = new XrayClientIdentity(state.PanelId, client.Email, client.Credential);
        var initial = NativeXrayClients.Access(state, identity, "phone", register: false);
        Assert.Null(initial);
        var approved = NativeXrayClients.Access(state, identity, "phone", register: true);
        Assert.True(approved?.Allowed);
        var stored = Assert.Single(state.Clients[0].DeviceHashes!);
        Assert.NotEqual("phone", stored);
        var request = new XrayClientCreate(inbound.Id, 1, inbound.Tag, client.Credential, state.PanelId, client.Email, true);
        NativeXrayClients.Bind(state, request, attach: false);
        var restored = state.Copy();
        NativeXrayClients.Bind(restored, request, attach: true);

        var targets = new Dictionary<int, string> { [1] = inbound.Tag };
        const string payload = """{"enabled":true,"expiryTime":0,"trafficLimit":4096,"ipLimit":3,"group":"new group"}""";
        var older = JsonSerializer.Deserialize<XrayClientPolicy>(payload, JsonSerializerOptions.Web)!;
        var saved = NativeXrayClients.SetPolicy(restored, identity, older, targets);
        Assert.Equal(XrayChangeState.Recorded, saved.State);
        var allowed = NativeXrayClients.Access(restored, identity, "phone", register: false);
        var unknown = NativeXrayClients.Access(restored, identity, "tablet", register: true);
        var anonymous = NativeXrayClients.Access(restored, identity, null, register: true);
        Assert.True(allowed?.Allowed);
        var permitted = Assert.Single(allowed!.HostIds!);
        Assert.Equal("first", permitted);
        Assert.False(unknown?.Allowed);
        Assert.False(anonymous?.Allowed);
        var other = older with { HostIds = ["absent"] };
        var invalid = NativeXrayClients.SetPolicy(restored, identity, other, targets);
        Assert.Equal(XrayChangeState.Rejected, invalid.State);
        var reset = older with { HostIds = [], LimitHwid = 0 };
        NativeXrayClients.SetPolicy(restored, identity, reset, targets);
        var unrestricted = NativeXrayClients.Access(restored, identity, null, register: false);
        Assert.True(unrestricted?.Allowed);
        Assert.Null(unrestricted!.HostIds);
        Assert.Null(restored.Clients[0].DeviceHashes);
    }

    [Fact]
    public void ReusingAVariantIdOnAnotherInboundDoesNotTransferTheGrant()
    {
        var state = new NativeXrayState();
        Add(state, 1, "first", 0);
        Add(state, 2, "second", 1);
        var client = state.Clients[0];
        var identity = new XrayClientIdentity(state.PanelId, client.Email, client.Credential);
        client.InboundIds.Add(2);
        var original = state.Inbounds[0];
        var other = state.Inbounds[1];
        var host = Assert.Single(original.Fields.PublishedVariants!);
        var moved = host with { InboundIds = [2] };
        state.Inbounds[0] = original with { Fields = original.Fields with { PublishedVariants = [] } };
        state.Inbounds[1] = other with { Fields = other.Fields with { PublishedVariants = [moved] } };
        var denied = NativeXrayClients.Access(state, identity, "phone", register: true);
        Assert.False(denied?.Allowed);
        Assert.Null(state.Clients[0].DeviceHashes);
    }

    [Fact]
    public async Task AuthorizesEachDeviceBeforeReturningMixedPlainEncodedOrCachedSubscriptions()
    {
        const string domain = "subscription.example.org";
        const string subscription = "Gate_Shared";
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var state = new NativeXrayState();
        var first = Add(state, 1, "zulu", 0);
        var second = Add(state, 2, "alpha", 1);
        bench.Db.XrayInterfaces.AddRange(first, second);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var protection = new EphemeralDataProtectionProvider();
        var store = new NativeXrayStore(bench.Scopes, protection, NullLogger<NativeXrayStore>.Instance);
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var options = new ConfigurationManager();
        await using var core = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var health = new PanelHealth(string.Empty, bench.DatabasePath);
        var updates = new ClientUpdateState();
        var local = new LocalComponents(bench.Scopes, health, updates, NullLogger<LocalComponents>.Instance);
        using var runtime = new NativeXrayRuntime(core, store, local, NullLogger<NativeXrayRuntime>.Instance);
        var inbounds = new NativeXrayInbounds(runtime);
        var clients = new NativeXrayClients(runtime);
        var gate = new XrayInterfaceGate();
        var access = new OnlineAccess(state);
        var service = new XrayConfigurationService(bench.Db, inbounds, clients, clients, access, access,
            protection, bench.Clock, gate, NullLogger<XrayConfigurationService>.Instance);
        var profile = await ImportAsync(first).ConfigureAwait(false);
        await ImportAsync(second).ConfigureAwait(false);

        var ledger = bench.Services.GetRequiredService<TrafficLedger>();
        var dns = bench.Services.GetRequiredService<DnsState>();
        var holders = bench.Services.GetRequiredService<DnsHolders>();
        var feed = new SubscriptionFeed(bench.Clients, bench.Configs, bench.Templates, ledger, bench.Resolver,
            dns, holders, bench.Panel, xray: service);
        var registrations = new ServiceCollection();
        registrations.AddSingleton<IXraySubscriptionSource>(service);
        registrations.AddSingleton<ISubscriptionSetSource>(feed);
        registrations.AddSingleton<SubscriptionChanges>();
        using var services = registrations.BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [domain] };

        var member = "/xray-" + profile.ToString("D");
        var ambiguous = await GetAsync(member, "phone, tablet").ConfigureAwait(false);
        Assert.Equal(404, ambiguous.Code);
        Assert.Null(state.Clients[0].DeviceHashes);
        var single = await GetAsync(member, "phone").ConfigureAwait(false);
        Assert.Equal(200, single.Code);
        Assert.Contains("zulu.example.org", single.Body);
        Assert.Null(state.Clients[1].DeviceHashes);
        var plain = await GetAsync("?format=xray-plain", "phone").ConfigureAwait(false);
        Assert.Equal(200, plain.Code);
        var links = plain.Body.Split('\n');
        Assert.Equal(2, links.Length);
        Assert.Contains("zulu.example.org", links[0]);
        Assert.Contains("alpha.example.org", links[1]);
        Assert.DoesNotContain("direct.example.org", plain.Body);

        foreach (var path in new[] { "?format=xray", "?format=xray-plain", "?format=mixed", member })
        {
            var valid = await GetAsync(path, "phone").ConfigureAwait(false);
            Assert.Equal(200, valid.Code);
            Assert.NotEmpty(valid.Tag);
            var absent = await GetAsync(path, null).ConfigureAwait(false);
            Assert.Equal(404, absent.Code);
            var rejected = await GetAsync(path, "tablet", "HEAD", valid.Tag).ConfigureAwait(false);
            Assert.Equal(404, rejected.Code);
            Assert.Empty(rejected.Body);
            Assert.Empty(rejected.Tag);
        }
        var cached = await GetAsync("?format=xray-plain", "phone", "GET", plain.Tag).ConfigureAwait(false);
        Assert.Equal(304, cached.Code);
        foreach (var format in new[] { "xray-json", "mihomo", "clash" })
        {
            var query = "?format=" + format;
            foreach (var path in new[] { query, member + query })
            {
                var approved = await GetAsync(path, "phone").ConfigureAwait(false);
                Assert.Equal(200, approved.Code);
                Assert.Contains("zulu.example.org", approved.Body);
                Assert.DoesNotContain("direct.example.org", approved.Body);
                var current = await GetAsync(path, "phone", "HEAD", approved.Tag).ConfigureAwait(false);
                Assert.Equal(304, current.Code);
                Assert.Empty(current.Body);
                var absent = await GetAsync(path, null).ConfigureAwait(false);
                Assert.Equal(404, absent.Code);
                var other = await GetAsync(path, "tablet", "HEAD", approved.Tag).ConfigureAwait(false);
                Assert.Equal(404, other.Code);
                Assert.Empty(other.Tag);
                Assert.Empty(other.Body);
            }
        }
        var replica = await service.ReadXrayAsync(subscription, ct).ConfigureAwait(false);
        Assert.NotNull(replica);
        Assert.Empty(replica.Members);

#pragma warning disable xUnit1030
        await VerifyProfileSettingsAsync().ConfigureAwait(false);

        async Task VerifyProfileSettingsAsync()
        {
            const string mixed = "?format=mixed";
            var previous = await GetAsync(mixed, "phone").ConfigureAwait(false);
            var original = await GetAsync("?format=xray", "phone").ConfigureAwait(false);
            var row = await bench.Db.XrayConfigurations.SingleAsync(item => item.Id == profile, ct).ConfigureAwait(false);
            var mtu = new SettingValue("mtu", true, "1390");
            var rules = new ProfileSettings(1, [mtu]);
            row.ClientSettingsJson = rules.Encode();
            await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
            var legacy = await GetAsync(mixed, "phone").ConfigureAwait(false);
            Assert.Equal(previous, legacy);
            var ignored = await GetAsync(mixed, "phone", version: "v2").ConfigureAwait(false);
            Assert.Equal(previous, ignored);
            var insecure = await GetAsync(mixed, "phone", version: "v1", secure: false).ConfigureAwait(false);
            Assert.Equal(previous, insecure);
            var text = await GetAsync("?format=xray-plain", "phone", version: "v1").ConfigureAwait(false);
            Assert.Equal(plain, text);
            var encoded = await GetAsync("?format=xray", "phone", version: "v1").ConfigureAwait(false);
            Assert.Equal(original, encoded);
            var file = await GetAsync(member, "phone", version: "v1").ConfigureAwait(false);
            Assert.Equal(single, file);

            var view = await GetAsync(mixed, "phone", version: "v1").ConfigureAwait(false);
            Assert.Equal(200, view.Code);
            Assert.NotEqual(legacy.Tag, view.Tag);
            using var doc = JsonDocument.Parse(view.Body);
            var entries = doc.RootElement.GetProperty("items").Deserialize<ConfigItem[]>(JsonSerializerOptions.Web);
            var main = Assert.Single(entries!, item => item.ClientSettings is not null);
            var peer = Assert.Single(entries!, item => item.ClientSettings is null);
            Assert.NotEqual(main.Id, peer.Id);
            var revision = SubscriptionAnswer.ConfigRevision(single.Body);
            Assert.Equal(revision, main.Revision);
            var policy = main.ClientSettings!;
            var identity = bench.Services.GetRequiredService<FederationStore>();
            var issuer = await identity.GetIdentityAsync(ct).ConfigureAwait(false);
            var expected = profile.ToString("D");
            Assert.Equal(issuer, policy.Issuer);
            Assert.Equal(expected, policy.Profile);
            Assert.Equal("xray", policy.Protocol);
            var section = Assert.Single(policy.Sections);
            Assert.True(section.Required);
            Assert.Equal("1390", section.Value);

            var same = await GetAsync(mixed, "phone", "GET", view.Tag, "v1").ConfigureAwait(false);
            Assert.Equal(304, same.Code);
            var rejected = await GetAsync(mixed, "tablet", "HEAD", view.Tag, "v1").ConfigureAwait(false);
            Assert.Equal(404, rejected.Code);
            Assert.Empty(rejected.Tag);
            var cleared = new ProfileSettings(2, []);
            row.ClientSettingsJson = cleared.Encode();
            await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
            var change = await GetAsync(mixed, "phone", "HEAD", view.Tag, "v1").ConfigureAwait(false);
            Assert.Equal(200, change.Code);
            Assert.NotEqual(view.Tag, change.Tag);
            Assert.Empty(change.Body);
            var after = await GetAsync(mixed, "phone", version: "v1").ConfigureAwait(false);
            Assert.Equal(change.Tag, after.Tag);
            Assert.Contains("\"sections\":[]", after.Body);
        }
#pragma warning restore xUnit1030

        async Task<Guid> ImportAsync(XrayInterfaceEntity binding)
        {
            var request = new XrayImportRequest(binding.Id, binding.Name);
            var id = await service.ImportAsync(request, ct).ConfigureAwait(false);
            var update = new XraySubscriptionRequest(subscription);
            await service.SetSubscriptionAsync(id, update, true, ct).ConfigureAwait(false);
            var again = await service.ImportAsync(request, ct).ConfigureAwait(false);
            Assert.Equal(id, again);
            var view = await service.ReadClientAsync(id, ct).ConfigureAwait(false);
            Assert.Equal(subscription, view.SubscriptionId);
            Assert.Equal(1, view.Policy?.LimitHwid);
            var host = Assert.Single(view.AvailableHosts);
            Assert.Equal(binding.Name, host.Id);
            var configuration = Assert.Single(view.Configurations);
            return configuration.Id;
        }

        async Task<(int Code, string Body, string Tag)> GetAsync(
            string path,
            string? device,
            string method = "GET",
            string? tag = null,
            string? version = null,
            bool secure = true)
        {
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            var address = new Uri($"https://{domain}{settings.Prefix}{subscription}{path}");
            context.Request.Host = new HostString(domain);
            context.Request.Scheme = secure ? "https" : "http";
            context.Request.Method = method;
            if (version is not null)
            {
                context.Request.Headers[ClientSettingsSnapshot.Header] = version;
            }
            context.Request.Path = address.AbsolutePath;
            context.Request.QueryString = new QueryString(address.Query);
            if (device is not null)
            {
                context.Request.Headers["X-Hwid"] = device;
            }
            if (tag is not null)
            {
                context.Request.Headers.IfNoneMatch = tag;
            }
            using var output = new MemoryStream();
            context.Response.Body = output;
            await SubscriptionAnswer.WriteAsync(context, settings, scopes).ConfigureAwait(false);
            var headers = context.Response.Headers;
            var vary = headers.Vary.ToString();
            var cache = headers.CacheControl.ToString();
            Assert.Contains("X-Hwid", vary);
            if (path == "?format=mixed")
            {
                Assert.Contains(ClientSettingsSnapshot.Header, vary);
            }
            Assert.Equal("no-store", cache);
            var bytes = output.ToArray();
            var text = Encoding.UTF8.GetString(bytes);
            return (context.Response.StatusCode, text, headers.ETag.ToString());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignedHelloAppliesTheNativeDevicePolicyAndReturnsThePublishedRevisions(bool alreadyRegistered)
    {
        const string domain = "subscription.example.org";
        const string subscription = "Gate_Shared";
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var state = new NativeXrayState();
        var target = Add(state, 1, "zulu", 1);
        var other = Add(state, 2, "alpha", 0);
        bench.Db.XrayInterfaces.AddRange(target, other);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [domain] };
        await using var app = HelloApplication(bench, settings);
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<NativeXrayStore>();
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var service = services.GetRequiredService<XrayConfigurationService>();
        var hello = services.GetRequiredService<XrayHelloOffer>();
        var signatures = services.GetRequiredService<FederationSignatures>();
        var update = new XraySubscriptionRequest(subscription);
        foreach (var binding in new[] { target, other })
        {
            var request = new XrayImportRequest(binding.Id, binding.Name);
            var id = await service.ImportAsync(request, ct).ConfigureAwait(false);
            await service.SetSubscriptionAsync(id, update, true, ct).ConfigureAwait(false);
        }

        var rows = await service.ListAsync(target.Id, ct).ConfigureAwait(false);
        var export = Context();
        var profiles = await XrayHelloLinks.ExportAsync(rows, export, ct).ConfigureAwait(false);
        var profile = Assert.Single(profiles);
        var link = Assert.Single(profile.Links, item => item.Contains("@zulu.example.org:", StringComparison.Ordinal));
        var (original, encoded) = XrayHelloLinks.Split(link);
        Assert.NotNull(encoded);
        var bytes = Base64Url.DecodeFromChars(encoded);
        var ticket = JsonSerializer.Deserialize<FederationSignedMessage>(bytes, FederationProtocol.Json)!;
        var identity = services.GetRequiredService<FederationStore>();
        var issuer = await identity.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var key = FederationSignatures.PublicKey(issuer);
        var publicKey = signatures.ReadPublicKey(key)!;
        var details = signatures.VerifyDocument<XrayHelloTicket>(ticket, publicKey, 2048);
        Assert.NotNull(details);
        Assert.Equal("https://subscription.example.org/api/hello", details.Address);
        var memberId = "xray-" + profile.Id.ToString("D");
        var memberPath = settings.Prefix + subscription + "/" + memberId;
        var memberUrl = "https://" + domain + memberPath;
        var member = new Uri(memberUrl);

        var forged = ticket with { Signature = string.Empty };
        var challenge = FederationSignatures.NewNonce();
        var unauthenticated = await SendAsync(forged, challenge, "phone").ConfigureAwait(false);
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(unauthenticated);
        Assert.Equal(404, status.StatusCode);
        await DeniedAsync().ConfigureAwait(false);
        await DeniedAsync("  ").ConfigureAwait(false);
        await DeniedAsync("phone,tablet").ConfigureAwait(false);
        await DeniedAsync("phone", "tablet").ConfigureAwait(false);
        var oversized = new string('a', 129);
        await DeniedAsync(oversized).ConfigureAwait(false);
        var devices = bench.Db.XrayDevices.AsNoTracking();
        Assert.Empty(devices);
        if (alreadyRegistered)
        {
            await GetAsync(member).ConfigureAwait(false);
            await DeniedAsync("tablet").ConfigureAwait(false);
            var registered = Assert.Single(devices);
            Assert.Equal(profile.ClientId, registered.ClientId);
        }

        var answer = await AskAsync(" phone ").ConfigureAwait(false);
        Assert.Equal("offered", answer.Status);
        Assert.NotNull(answer.Offer);
        var registeredTarget = devices.Where(item => item.ClientId == profile.ClientId);
        Assert.Single(registeredTarget);
        var features = answer.Offer.Features;
        var sourceJson = Assert.IsType<JsonElement>(features[FeatureNames.Subscription]);
        var source = sourceJson.Deserialize<SubscriptionFeature>(FederationProtocol.Json)!;
        var offeredJson = Assert.IsType<JsonElement>(features["xrayProfile"]);
        var offered = offeredJson.Deserialize<XrayOfferedProfile>(FederationProtocol.Json)!;
        Assert.Equal(memberId, offered.Member);
        var variant = Assert.Single(offered.Variants);
        var fingerprint = XrayHelloLinks.Fingerprint(original);
        Assert.Equal(fingerprint, variant);
        var address = new Uri(source.Url);
        var feed = await GetAsync(address).ConfigureAwait(false);
        var lines = Convert.FromBase64String(feed.Body);
        var plain = Encoding.UTF8.GetString(lines);
        Assert.Contains("alpha.example.org", plain);
        Assert.Contains("zulu.example.org", plain);
        Assert.DoesNotContain("direct.example.org", plain);
        var single = await GetAsync(member).ConfigureAwait(false);
        Assert.Equal(original, single.Body);
        var expectedFeed = "\"" + source.Revision + "\"";
        var expectedMember = "\"" + source.ConfigurationRevision + "\"";
        Assert.Equal(expectedFeed, feed.Tag);
        Assert.Equal(expectedMember, single.Tag);
        var again = await AskAsync("phone").ConfigureAwait(false);
        Assert.Equal("offered", again.Status);
        await DeniedAsync("tablet").ConfigureAwait(false);
        Assert.Single(registeredTarget);

        DefaultHttpContext Context()
        {
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            context.Request.Host = new HostString(domain);
            context.Request.Scheme = "https";
            return context;
        }

        Task<IResult> SendAsync(
            FederationSignedMessage document,
            string nonce,
            params string[] hwids)
        {
            var context = Context();
            context.Request.Method = "POST";
            context.Request.Path = ServiceDesk.HelloPath;
            if (hwids.Length != 0)
            {
                context.Request.Headers[SubscriptionAnswer.DeviceHeader] = hwids;
            }
            var body = new XrayHelloRequest(document, nonce);
            return hello.OfferAsync(context, body, ct);
        }

        async Task<XrayHelloAnswer> AskAsync(params string[] hwids)
        {
            var nonce = FederationSignatures.NewNonce();
            var result = await SendAsync(ticket, nonce, hwids).ConfigureAwait(false);
            var value = Assert.IsAssignableFrom<IValueHttpResult>(result);
            var signed = Assert.IsType<FederationSignedMessage>(value.Value);
            const int maxAnswer = 512 * 1024;
            var verified = signatures.VerifyDocument<XrayHelloAnswer>(signed, publicKey, maxAnswer);
            Assert.NotNull(verified);
            Assert.Equal("xray-hello-response-v1", verified.Purpose);
            Assert.Equal(nonce, verified.Nonce);
            Assert.Equal(profile.Id, verified.Profile);
            return verified;
        }

        async Task DeniedAsync(params string[] hwids)
        {
            var denied = await AskAsync(hwids).ConfigureAwait(false);
            Assert.Equal("unpublished", denied.Status);
            Assert.Null(denied.Offer);
        }

        async Task<(string Body, string Tag)> GetAsync(Uri uri)
        {
            var context = Context();
            context.Request.Method = "GET";
            context.Request.Path = uri.AbsolutePath;
            context.Request.QueryString = new QueryString(uri.Query);
            context.Request.Headers[SubscriptionAnswer.DeviceHeader] = "phone";
            using var output = new MemoryStream();
            context.Response.Body = output;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            await SubscriptionAnswer.WriteAsync(context, settings, scopes).ConfigureAwait(false);
            Assert.Equal(200, context.Response.StatusCode);
            var data = output.ToArray();
            var body = Encoding.UTF8.GetString(data);
            var tag = context.Response.Headers.ETag.ToString();
            return (body, tag);
        }
    }

    private static WebApplication HelloApplication(
        Bench bench,
        SubscriptionSettings settings,
        IDataProtectionProvider? sharedProtection = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.AddXray();
        var protection = sharedProtection ?? new EphemeralDataProtectionProvider();
        if (sharedProtection is not null)
        {
            builder.Services.AddScoped<ProfileAdmission>();
            builder.Services.AddScoped<ProfileAdmissionSync>();
            builder.Services.AddScoped<ISubscriptionSetSource>(provider =>
            {
                var service = provider.GetRequiredService<IXraySubscriptionSource>();
                var ledger = bench.Services.GetRequiredService<TrafficLedger>();
                var resolver = bench.Services.GetRequiredService<DnsState>();
                var holders = bench.Services.GetRequiredService<DnsHolders>();
                return new SubscriptionFeed(bench.Clients, bench.Configs, bench.Templates, ledger, bench.Resolver,
                    resolver, holders, bench.Panel, xray: service);
            });
        }
        var store = new NativeXrayStore(bench.Scopes, protection, NullLogger<NativeXrayStore>.Instance);
        var health = new PanelHealth(string.Empty, bench.DatabasePath);
        var subscriptions = new SubscriptionState { Current = settings };
        var core = new RunningCore();
        var dns = bench.Services.GetRequiredService<DnsState>();
        var network = new Ledger();
        var sets = new DnsSets(network, bench.Clock);
        builder.Services.AddSingleton(dns).AddSingleton(sets);
        builder.Services.AddSingleton(bench.Db).AddSingleton(bench.Geo).AddSingleton(bench.Resolver)
            .AddSingleton<TimeProvider>(bench.Clock).AddSingleton<IDataProtectionProvider>(protection)
            .AddSingleton(store).AddSingleton(health).AddSingleton<LocalComponents>()
            .AddSingleton<IXrayCoreProcess>(core).AddSingleton(subscriptions).AddSingleton<ClientUpdateState>()
            .AddSingleton<PanelSettings>().AddSingleton<CertificateSelection>().AddSingleton<FederationSignatures>()
            .AddScoped<FederationStore>().AddSingleton<IFederationAvailability, NoMirrors>()
            .AddSingleton<SourcesOffer>().AddSingleton<UpdatesOffer>();
        return builder.Build();
    }

    private sealed class NoMirrors : IFederationAvailability
    {
        public Task<string[]> ReadAsync(CancellationToken ct) => Task.FromResult<string[]>([]);
    }

    private sealed class RunningCore : IXrayCoreProcess
    {
        public string State => "running";
        public bool Running => true;
        public int Port => 26711;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task ValidateAsync(string config, CancellationToken ct) => Task.CompletedTask;
        public string? Applied { get; private set; }

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Applied = config;
            return Task.CompletedTask;
        }
        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) => Task.FromResult(NativeXrayUsage.Empty);
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static XrayInterfaceEntity Add(NativeXrayState state, int id, string name, int order)
    {
        var address = name + ".example.org";
        var host = new XrayHostGroup(name, [id], [address], 443, false);
        var input = new XrayInterfaceFields(name, "", 443, "", "/", "auto", "example.org:443",
            ["example.org"], ["01"], null, "direct.example.org", null, PublishedVariants: [host], SubSortIndex: order);
        var fields = XrayInterfaceBuilder.WithGeneratedKey(input);
        var inbound = new NativeXrayInbound(id, name, fields, true);
        state.Inbounds.Add(inbound);
        var key = Guid.NewGuid();
        var policy = new XrayClientPolicy(true, 0, 0, 0, "test", 1, [name]);
        var hosts = new Dictionary<string, int> { [name] = id };
        var client = new NativeXrayClient(name, key, policy, [id], HostInbounds: hosts);
        state.Clients.Add(client);
        return new XrayInterfaceEntity
        {
            Id = Guid.NewGuid(), PanelId = state.PanelId, Name = name, Tag = name, InboundId = id,
            Managed = true, PublishedHost = fields.PublishedHost
        };
    }

    private sealed class OnlineAccess : IXrayInventory, IXraySubscriptionPolicy
    {
        private readonly NativeXrayState _state;

        /// <summary>
        /// ctor
        /// </summary>
        public OnlineAccess(NativeXrayState state)
        {
            _state = state;
        }

        public Task<XraySubscriptionAccess> ReadAccessAsync(
            XrayClientIdentity identity,
            string? device,
            CancellationToken ct,
            bool preview = false)
        {
            var access = NativeXrayClients.Access(_state, identity, device, register: true, preview)!;
            return Task.FromResult(access);
        }

        public Task<IReadOnlyList<XrayInbound>> ListInboundsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<XrayHostGroup>> ListHostsAsync(CancellationToken ct, string? panelId = null) =>
            throw new NotSupportedException();
    }
}
