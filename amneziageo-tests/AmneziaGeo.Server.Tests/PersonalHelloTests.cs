using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HttpStatusCode = System.Net.HttpStatusCode;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace AmneziaGeo.Server.Tests;

internal static class PersonalHelloFixture
{
    internal static (PersonalOwnerEntity Owner, PersonalDeviceEntity Device) Register(Bench bench)
    {
        var owner = new PersonalOwnerEntity { Name = "customer" };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity
        {
            OwnerId = owner.Id,
            HardwareHash = "device",
            InstallationHash = "installation",
            Name = "tablet",
            Allowed = true,
        };
        bench.Db.PersonalDevices.Add(device);
        return (owner, device);
    }
}

public partial class ServiceTests
{
    [Fact]
    public async Task PersonalAwgHelloKeepsProfileSettingsAndRejectsLegacyGroupsAndReplicas()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var draft = ConfigDefaults.Fresh("awg1") with { IsDefault = true, Host = "vpn.example" };
        var saved = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        var endpoint = saved.Record!;
        var first = ClientDefaults.Fresh(endpoint.Id, "first");
        var second = ClientDefaults.Fresh(endpoint.Id, "second") with { SubscriptionId = first.SubscriptionId };
        var added = await bench.Clients.AddAsync(first, ct).ConfigureAwait(false);
        var neighbor = await bench.Clients.AddAsync(second, ct).ConfigureAwait(false);
        var client = added.Record!;
        var legacy = neighbor.Record!;
        var (owner, device) = PersonalHelloFixture.Register(bench);
        var store = bench.Services.GetRequiredService<FederationStore>();
        var local = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        var profile = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            ServerId = local,
            Protocol = AccessProtocol.Awg,
            InterfaceId = endpoint.Id.ToString(CultureInfo.InvariantCulture),
            BindingId = client.Id.ToString(CultureInfo.InvariantCulture),
            Generation = 1,
            Allowed = true,
            Provisioned = true,
        };
        bench.Db.PersonalProfiles.Add(profile);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var subscribed = await bench.Clients.SubscribedAsync(first.SubscriptionId, ct).ConfigureAwait(false);
        var visible = Assert.Single(subscribed);
        Assert.Equal(legacy.Id, visible.Id);
        var hidden = await bench.Clients.SubscriptionHasKeyAsync(first.SubscriptionId, client.PublicKey, ct)
            .ConfigureAwait(false);
        Assert.False(hidden);
        var existing = await bench.Clients.SubscriptionHasKeyAsync(first.SubscriptionId, legacy.PublicKey, ct)
            .ConfigureAwait(false);
        Assert.True(existing);

        var point = Point(endpoint);
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [] };
        var subscriptions = new SubscriptionState { Current = settings };
        var tickets = new SpeedTickets(bench.Clock);
        var web = new WebOptions();
        var subscription = new SubscriptionOffer(subscriptions, PanelDefaults.Settings, web, bench.Scopes);
        var configs = new ConfigsOffer(subscriptions, PanelDefaults.Settings, web, bench.Scopes);
        var linked = new LinkedNodesOffer(bench.Scopes, bench.Clock, NullLogger<LinkedNodesOffer>.Instance);
        var features = new IHelloFeature[] { subscription, configs, linked, new DefaultOffer() };
        var lifetime = Life();
        var json = new JsonOptions();
        var options = Options.Create(json);
        var desk = new ServiceDesk(bench.Scopes, tickets, features, subscriptions, lifetime, options, NullLogger<ServiceDesk>.Instance);
        var token = Token(client.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
        var answer = await AskAsync(desk, point, token).ConfigureAwait(false);
        Assert.Equal(200, answer.Status);
        var offered = Offered(client, endpoint, token, answer);
        var properties = offered.EnumerateObject();
        var only = Assert.Single(properties);
        Assert.Equal(FeatureNames.Default, only.Name);

        var peerProof = Token(client.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
        var stamp = new FederationSignedMessage(local, "", "");
        var transport = new VpnTransportRequest(local, profile.InterfaceId, client.Id, 1, "", stamp);
        var payload = new { vpnTransport = transport };
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, Web);
        var shared = PeerToken.Shared(client.PrivateKey, endpoint.PublicKey);
        var encrypted = PeerToken.Seal(shared, peerProof.Nonce!, body, PeerToken.SaysContext);
        var linkedRequest = peerProof with { Says = encrypted };
        var rejected = await AskAsync(desk, point, linkedRequest).ConfigureAwait(false);
        Assert.Equal(403, rejected.Status);

        var legacyProof = Token(legacy.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
        var normal = await AskAsync(desk, point, legacyProof).ConfigureAwait(false);
        Assert.Equal(200, normal.Status);
        var old = Offered(legacy, endpoint, legacyProof, normal);
        var hasSubscription = old.TryGetProperty(FeatureNames.Subscription, out _);
        Assert.True(hasSubscription);
        var oldConfigs = old.GetProperty(FeatureNames.Configs);
        var oldItems = oldConfigs.GetProperty("items").EnumerateArray();
        var oldItem = Assert.Single(oldItems);
        var memberId = oldItem.GetProperty("id").GetString();
        var number = legacy.Id.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(number, memberId);

        device.Revoked = true;
        await DeniedAsync().ConfigureAwait(false);
        device.Revoked = false;
        device.Allowed = false;
        await DeniedAsync().ConfigureAwait(false);
        device.Allowed = true;
        owner.Enabled = false;
        await DeniedAsync().ConfigureAwait(false);
        owner.Enabled = true;
        profile.Provisioned = false;
        await DeniedAsync().ConfigureAwait(false);
        profile.Provisioned = true;
        profile.Retiring = true;
        await DeniedAsync().ConfigureAwait(false);
        profile.Retiring = false;
        profile.Allowed = false;
        await DeniedAsync().ConfigureAwait(false);

        profile.Allowed = true;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var revocation = new RevokeDuringOffer(bench, profile);
        var changing = Desk(bench, tickets, subscriptions, webSocket: revocation);
        var concurrentProof = Token(client.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
        var concurrent = await AskAsync(changing, point, concurrentProof).ConfigureAwait(false);
        Assert.False(profile.Allowed);
        Assert.Equal(403, concurrent.Status);

        async Task DeniedAsync()
        {
            await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
            var proof = Token(client.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
            var denied = await AskAsync(desk, point, proof).ConfigureAwait(false);
            Assert.Equal(403, denied.Status);
        }
    }

    private sealed class RevokeDuringOffer : IHelloFeature
    {
        private readonly Bench _bench;
        private readonly PersonalProfileEntity _profile;

        /// <summary>
        /// ctor
        /// </summary>
        public RevokeDuringOffer(Bench bench, PersonalProfileEntity profile)
        {
            _bench = bench;
            _profile = profile;
        }

        public string Name => FeatureNames.WebSocket;

        public async ValueTask<object?> OfferAsync(HelloPeer peer, CancellationToken ct)
        {
            _profile.Allowed = false;
            await _bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
            return null;
        }
    }
}

public sealed partial class XrayHelloApiTests
{
    [Fact]
    public async Task PersonalXrayHelloRevokesOldTicketsAndExcludesReplicaGrants()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        using var certificate = Certificate(bench.Clock.Now);
        var (binding, link, feed) = await SeedAsync(bench, ct).ConfigureAwait(false);
        var row = Row(binding, link);
        var wrong = row with { ClientId = Guid.NewGuid() };
        var rows = new[] { row, wrong };
        var settings = new SubscriptionSettings { IsEnabled = true };
        var subscriptions = new SubscriptionState { Current = settings };
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var builder = Application(certificate);
        await using var app = Panel(builder, bench, subscriptions, signer, feed, rows);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = Client(app, certificate);
        const string path = "/panel/export";
        var first = await client.GetFromJsonAsync<XrayConfigurationView[]>(path, ct).ConfigureAwait(false);
        Assert.NotNull(first);
        var valid = Assert.Single(first[0].Links);
        var mismatch = Assert.Single(first[1].Links);
        Assert.Equal(link, mismatch);
        var (signed, ticket, key) = ReadTicket(valid, signer);
        var store = bench.Services.GetRequiredService<FederationStore>();
        var roles = new[] { "subscriptions", "amnezia" };
        foreach (var role in roles)
        {
            var choices = await store.ReadXrayChoicesAsync(role, ct).ConfigureAwait(false);
            Assert.Single(choices);
        }

        var (_, device) = PersonalHelloFixture.Register(bench);
        binding.Client.PersonalDeviceId = device.Id;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var next = await client.GetFromJsonAsync<XrayConfigurationView[]>(path, ct).ConfigureAwait(false);
        Assert.NotNull(next);
        var unsigned = Assert.Single(next[0].Links);
        Assert.Equal(link, unsigned);
        foreach (var role in roles)
        {
            var choices = await store.ReadXrayChoicesAsync(role, ct).ConfigureAwait(false);
            Assert.Empty(choices);
        }

        var nonce = FederationSignatures.NewNonce();
        var request = new XrayHelloRequest(signed, nonce);
        using var response = await client.PostAsJsonAsync(ticket.Address, request, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = await response.Content.ReadFromJsonAsync<FederationSignedMessage>(ct).ConfigureAwait(false);
        Assert.NotNull(reply);
        const int maxReply = 512 * 1024;
        var answer = signer.VerifyDocument<XrayHelloAnswer>(reply, key, maxReply);
        Assert.NotNull(answer);
        Assert.Equal("revoked", answer.Status);
        Assert.Equal(nonce, answer.Nonce);
        Assert.Equal(binding.Id, answer.Profile);
        Assert.Null(answer.Offer);
    }
}
