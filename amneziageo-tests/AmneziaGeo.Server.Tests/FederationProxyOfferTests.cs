using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed partial class FederationNodesTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateQuicOfferReachesConfigAndHelloAndWithdrawsByScope(bool anonymous)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Node("relay", "proxy");
        using var mirror = new Node("vpn");
        await ConnectAsync(source, mirror, ct).ConfigureAwait(false);
        var roles = new FederationRole[] { new("proxy", "send") };
        var invite = await source.Pairing.InviteAsync(new(source.Address, roles), ct).ConfigureAwait(false);
        var directions = FederationProtocol.Invert(roles);
        var pair = await mirror.Pairing.PairAsync(new(invite.Data!.Invitation, mirror.Address, directions), ct)
            .ConfigureAwait(false);
        Assert.Equal(200, pair.Status);

        var target = new ProxyDestination("vpn.example.test", 45181);
        var advertisedHash = LinkedNodesOffer.Target(target.Host, target.Port);
        const string pin = "A32947E80116891843DDD12B4C195D7D1AACC20119A1E285C31FD7FDF67538A5";
        var secret = anonymous ? string.Empty : Guid.NewGuid().ToString("D");
        var now = DateTimeOffset.UtcNow;
        source.ProxyItems = [new("41", "relay.example.test", 443, Transport: "quic", RequiresAuth: !anonymous,
            TargetHashes: [advertisedHash])];
        var offered = new FederationQuicOffer(41, "QUIC", "relay.example.test", 443, "custom-tunnel",
            "identity.example.test", pin, secret, anonymous, now);
        var fixture = new TestQuicSource(target, offered);
        var signatures = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var remote = new FederationProxyOffers(source.Store, signatures, source, fixture, TimeProvider.System);

        var catalogs = (await mirror.RefreshAsync(ct).ConfigureAwait(false)).Catalogs;
        Assert.True(Assert.Single(catalogs).PublishToClients);
        var publicJson = JsonSerializer.Serialize(catalogs, FederationProtocol.Json);
        Assert.DoesNotContain("custom-tunnel", publicJson);
        Assert.DoesNotContain(pin, publicJson);
        if (!anonymous)
        {
            Assert.DoesNotContain(secret, publicJson);
        }

        var endpoint = ConfigDefaults.Fresh("awg0") with { Id = 13, Host = target.Host, ListenPort = target.Port };
        var member = ClientDefaults.Fresh(endpoint.Id, "dev") with { Id = 8, IsEnabled = true };
        var proxyStore = new TransportProxyStore(mirror.Database);
        var receiver = new FederationProxyOffers(mirror.Store, signatures, mirror, fixture, TimeProvider.System);
        var panel = new PanelStore(mirror.Database);
        var services = new ServiceCollection()
            .AddSingleton(proxyStore)
            .AddSingleton(panel)
            .AddSingleton(mirror.Store)
            .AddSingleton(mirror.Sync)
            .AddSingleton(receiver)
            .AddSingleton(TimeProvider.System)
            .AddScoped<LinkedProxyOffers>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var factory = provider.GetRequiredService<IServiceScopeFactory>();
        var hello = new ProxyOffer(factory, modern: true);
        var peer = new HelloPeer(member, endpoint, null, new DefaultHttpContext());
        var old = Assert.IsType<ProxiesFeatureV2>(await hello.OfferAsync(peer, ct).ConfigureAwait(false));
        Assert.Empty(old.Items);

        source.QuicOffers = remote;
        var encoded = await ProxyOffer.ConfigAsync(scope.ServiceProvider, endpoint, member, null, target.Host, ct)
            .ConfigureAwait(false);
        Assert.NotNull(encoded);
        var bytes = Convert.FromBase64String(encoded);
        var clientJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var fromConfig = JsonSerializer.Deserialize<ProxiesFeatureV2>(bytes, clientJson);
        Assert.NotNull(fromConfig);
        Assert.True(fromConfig.Automatic);
        Assert.NotNull(fromConfig.Proof);
        var expectedId = $"linked-{source.Id:N}-41";
        var candidate = Assert.Single(fromConfig.Items);
        Assert.Equal(expectedId, candidate.Id);
        Assert.Equal("custom-tunnel", candidate.Path);
        Assert.Equal(new ProxyTlsV2(true, "identity.example.test", pin), candidate.Tls);
        Assert.Equal(secret, candidate.Auth.Credential);
        Assert.Equal(anonymous, candidate.Anonymous);
        Assert.Equal(target, Assert.Single(candidate.Targets!.Destinations));

        var modern = Assert.IsType<ProxiesFeatureV2>(await hello.OfferAsync(peer, ct).ConfigureAwait(false));
        Assert.Equal(expectedId, Assert.Single(modern.Items).Id);
        Assert.Equal(fromConfig.Source, modern.Source);
        var legacyOffer = new ProxyOffer(factory);
        var legacy = Assert.IsType<ProxiesFeature>(await legacyOffer.OfferAsync(peer, ct).ConfigureAwait(false));
        Assert.Empty(legacy.Items);

        var different = peer with { Endpoint = endpoint with { ListenPort = target.Port + 1 } };
        var unavailable = Assert.IsType<ProxiesFeatureV2>(await hello.OfferAsync(different, ct).ConfigureAwait(false));
        Assert.Empty(unavailable.Items);

        Assert.True(await source.UpdateAsync(policy => policy with { PublishToClients = false }, ct).ConfigureAwait(false));
        var empty = Assert.IsType<ProxiesFeatureV2>(await hello.OfferAsync(peer, ct).ConfigureAwait(false));
        Assert.Equal(fromConfig.Source, empty.Source);
        Assert.NotNull(empty.Proof);
        Assert.False(empty.Automatic);
        Assert.Empty(empty.Items);
        using var refreshed = provider.CreateScope();
        var emptyConfig = await ProxyOffer.ConfigAsync(refreshed.ServiceProvider, endpoint, member, null, target.Host, ct)
            .ConfigureAwait(false);
        Assert.NotNull(emptyConfig);
        var emptyBytes = Convert.FromBase64String(emptyConfig);
        var emptySnapshot = JsonSerializer.Deserialize<ProxiesFeatureV2>(emptyBytes, clientJson);
        Assert.NotNull(emptySnapshot);
        Assert.Equal(fromConfig.Source, emptySnapshot.Source);
        Assert.NotNull(emptySnapshot.Proof);
        Assert.False(emptySnapshot.Automatic);
        Assert.Empty(emptySnapshot.Items);
        await mirror.Store.RevokePeerAsync(source.Id, ct).ConfigureAwait(false);
        var withdrawn = Assert.IsType<ProxiesFeatureV2>(await hello.OfferAsync(peer, ct).ConfigureAwait(false));
        Assert.Empty(withdrawn.Items);
    }

    private sealed class TestQuicSource : IFederationQuicSource
    {
        private readonly ProxyDestination _target;
        private readonly FederationQuicOffer _offer;

        /// <summary>
        /// ctor
        /// </summary>
        public TestQuicSource(ProxyDestination target, FederationQuicOffer offer)
        {
            _target = target;
            _offer = offer;
        }

        public Task<FederationQuicOffer[]> ReadAsync(
            FederationExchangeState peer,
            ProxyDestination target,
            long[] ids,
            CancellationToken ct)
        {
            var items = _target == target && ids.Contains(_offer.Id)
                ? new[] { _offer } : Array.Empty<FederationQuicOffer>();
            return Task.FromResult(items);
        }
    }
}
