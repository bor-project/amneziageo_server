using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed partial class FederationNodesTests
{
    [Fact]
    public async Task ServerPriorityKeepsTieOrderAndAppliesTheTemplateDefaultToASignedCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Node("relay", "proxy");
        using var mirror = new Node("vpn");
        var roles = new FederationRole[] { new("proxy", "send") };
        await PairNodesAsync(source, mirror, roles, ct).ConfigureAwait(false);
        var target = new ProxyDestination("vpn.example.test", 45181);
        var hash = LinkedNodesOffer.Target(target.Host, target.Port);
        var now = DateTimeOffset.UtcNow;
        source.ProxyItems = [new("41", "relay.example.test", 443, Transport: "quic", RequiresAuth: false, TargetHashes: [hash])];
        var offered = new FederationQuicOffer(41, "QUIC", "relay.example.test", 443, "custom-tunnel",
            "identity.example.test", "", "", true, now);
        var fixture = new TestQuicSource(target, offered);
        var signatures = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        source.QuicOffers = new FederationProxyOffers(source.Store, signatures, source, fixture, TimeProvider.System);
        Assert.True(Assert.Single((await mirror.RefreshAsync(ct).ConfigureAwait(false)).Catalogs).PublishToClients);

        var proxies = new TransportProxyStore(mirror.Database);
        var one = new TransportProxyEntity
        {
            Name = "One", Host = "one.example.test", Port = 443, Path = "one", Hosted = false, UpstreamCredential = "one-token",
        };
        var two = new TransportProxyEntity
        {
            Name = "Two", Host = "two.example.test", Port = 443, Path = "two", Hosted = false, UpstreamCredential = "two-token",
        };
        var first = await proxies.SaveAsync(0, one, ct).ConfigureAwait(false);
        var second = await proxies.SaveAsync(0, two, ct).ConfigureAwait(false);
        var localFirst = second.Id.ToString(CultureInfo.InvariantCulture);
        var localSecond = first.Id.ToString(CultureInfo.InvariantCulture);
        var linked = $"linked-{source.Id:N}-41";
        var panel = new PanelStore(mirror.Database);
        var receiver = new FederationProxyOffers(mirror.Store, signatures, mirror, fixture, TimeProvider.System);
        var services = new ServiceCollection()
            .AddSingleton(proxies).AddSingleton(panel).AddSingleton(mirror.Store).AddSingleton(mirror.Sync)
            .AddSingleton(receiver).AddSingleton(TimeProvider.System).AddScoped<LinkedProxyOffers>();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IServiceScopeFactory>();
        var hello = new ProxyOffer(factory, modern: true);
        var legacy = new ProxyOffer(factory);
        var template = new ClientTemplate { Name = "Priority", ProxyIds = [second.Id, first.Id] };
        var endpoint = ConfigDefaults.Fresh("awg0") with { Id = 13, Host = target.Host, ListenPort = target.Port };
        var member = ClientDefaults.Fresh(endpoint.Id, "dev") with { Id = 8, IsEnabled = true };
        var disabled = await ReadOffersAsync(template, [localFirst, localSecond, linked], false).ConfigureAwait(false);
        var enable = template with { UseProxyByDefault = true };
        Assert.True(await mirror.UpdateAsync(role => role with { ProxyPriority = 100 }, ct).ConfigureAwait(false));
        var enabled = await ReadOffersAsync(enable, [linked, localFirst, localSecond], true).ConfigureAwait(false);
        Assert.NotEqual(disabled.PolicySignature, enabled.PolicySignature);
        Assert.True(await mirror.UpdateAsync(role => role with { ProxyPriority = -10 }, ct).ConfigureAwait(false));
        await ReadOffersAsync(enable, [localFirst, localSecond, linked], true).ConfigureAwait(false);

        var empty = template with { UseProxyByDefault = true, ProxyIds = [] };
        Assert.True(await source.UpdateAsync(role => role with { PublishToClients = false }, ct).ConfigureAwait(false));
        await ReadOffersAsync(empty, [], false).ConfigureAwait(false);

        async Task<ProxiesFeatureV2> ReadOffersAsync(ClientTemplate settings, string[] order, bool useDefault)
        {
            using var scope = provider.CreateScope();
            var export = await ProxyOffer.ConfigAsync(scope.ServiceProvider, endpoint, member, settings, target.Host, ct)
                .ConfigureAwait(false);
            Assert.NotNull(export);
            var repeated = await ProxyOffer.ConfigAsync(scope.ServiceProvider, endpoint, member, settings, target.Host, ct)
                .ConfigureAwait(false);
            Assert.Equal(export, repeated);
            var bytes = Convert.FromBase64String(export);
            var config = JsonSerializer.Deserialize<ProxiesFeatureV2>(bytes, JsonSerializerOptions.Web);
            Assert.NotNull(config);
            var peer = new HelloPeer(member, endpoint, settings, new DefaultHttpContext());
            var live = Assert.IsType<ProxiesFeatureV2>(await hello.OfferAsync(peer, ct).ConfigureAwait(false));
            Assert.Equal(order, config.Items.Select(item => item.Id));
            Assert.Equal(order, live.Items.Select(item => item.Id));
            Assert.Equal(useDefault, config.UseProxyByDefault);
            Assert.Equal(useDefault, live.UseProxyByDefault);
            Assert.Equal(config.PolicySignature, live.PolicySignature);
            using var configDocument = JsonDocument.Parse(bytes);
            var configItems = configDocument.RootElement.GetProperty("items");
            AssertPolicy(config, configItems, useDefault);
            var helloDocument = JsonSerializer.SerializeToElement(live, JsonSerializerOptions.Web);
            var helloItems = helloDocument.GetProperty("items");
            AssertPolicy(live, helloItems, useDefault);

            var previous = Assert.IsType<ProxiesFeature>(await legacy.OfferAsync(peer, ct).ConfigureAwait(false));
            var previousJson = JsonSerializer.SerializeToElement(previous, JsonSerializerOptions.Web);
            Assert.False(previousJson.TryGetProperty("useProxyByDefault", out _));
            Assert.False(previousJson.TryGetProperty("policySignature", out _));
            if (settings.ProxyIds.Count > 0)
            {
                Assert.Equal([localFirst, localSecond], previous.Items.Select(item => item.Id));
            }

            return config;
        }

        static void AssertPolicy(ProxiesFeatureV2 catalog, JsonElement items, bool useDefault)
        {
            var proof = catalog.Proof;
            Assert.NotNull(proof);
            Assert.NotNull(catalog.PolicySignature);
            var publicKey = Convert.FromBase64String(proof.PublicKey);
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(publicKey, out var length);
            Assert.Equal(publicKey.Length, length);
            var signature = Convert.FromBase64String(catalog.PolicySignature);
            var payload = ProxyPolicyProof.Body(catalog.Source, proof.Issuer, catalog.Automatic, useDefault, items);
            var changedDefault = ProxyPolicyProof.Body(catalog.Source, proof.Issuer, catalog.Automatic, !useDefault, items);
            Assert.True(verifier.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            Assert.False(verifier.VerifyData(changedDefault, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

            if (catalog.Items.Count > 1)
            {
                var swapped = new[] { catalog.Items[1], catalog.Items[0] }.Concat(catalog.Items.Skip(2)).ToArray();
                var swappedItems = JsonSerializer.SerializeToElement(swapped, JsonSerializerOptions.Web);
                var swappedPayload = ProxyPolicyProof.Body(catalog.Source, proof.Issuer, catalog.Automatic, useDefault, swappedItems);
                Assert.False(verifier.VerifyData(swappedPayload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
                var altered = catalog.Items.ToArray();
                altered[0] = altered[0] with { Host = "other.example.test" };
                var alteredItems = JsonSerializer.SerializeToElement(altered, JsonSerializerOptions.Web);
                var alteredPayload = ProxyPolicyProof.Body(catalog.Source, proof.Issuer, catalog.Automatic, useDefault, alteredItems);
                Assert.False(verifier.VerifyData(alteredPayload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            }
        }
    }

    [Fact]
    public async Task TemplateProxyDefaultStartsOffAfterUpgradeAndSurvivesOlderEdits()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var draft = new ClientTemplate { Name = "Existing", UseProxyByDefault = true };
        var created = await bench.Templates.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk);
        var id = created.Record!.Id;
        var migrator = bench.Db.GetService<IMigrator>();
        await migrator.MigrateAsync("20270102120000_ProxyProvisioning", ct).ConfigureAwait(false);
        await migrator.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        Assert.False(bench.Db.Database.HasPendingModelChanges());
        bench.Db.ChangeTracker.Clear();
        var migrated = await bench.Templates.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(migrated);
        Assert.False(migrated.UseProxyByDefault);

        var request = new TemplateRequest(migrated.Name, [], [], null, null);
        var optIn = request with { UseProxyByDefault = true };
        var changed = TemplateAnswers.Change(optIn, migrated);
        var saved = await bench.Templates.ChangeAsync(id, changed, null, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk);
        var read = await bench.Templates.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(read);
        Assert.True(read.UseProxyByDefault);
        Assert.True(TemplateAnswers.Change(request, read).UseProxyByDefault);
        var optOut = request with { UseProxyByDefault = false };
        Assert.False(TemplateAnswers.Change(optOut, read).UseProxyByDefault);
    }
}
