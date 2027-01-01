using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class PackageUdpTargetCatalogTests
{
    [Fact]
    public void AddsOnlyMatchingGrantsAndKeepsManualTargets()
    {
        var manual = new ProxyDestination("local.example", 51820);
        var granted = new ProxyDestination("peer.example", 51821);
        var original = Catalog([manual]);
        var choices = PackageUdpTargetCatalog.Choices(original, new HashSet<long> { 1 });
        var choice = Assert.Single(choices);
        var grant = new PackageUdpGrant(1, choice.Key, [manual, granted]);
        var expires = DateTimeOffset.UtcNow.AddSeconds(45);
        var overlay = new PackageUdpOverlay(1, expires, [grant]);
        var current = PackageUdpTargetCatalog.Apply(original, overlay);
        var policy = Assert.Single(current.Proxies).Targets;

        Assert.True(ProxyTargetRules.Allows(policy, manual.Host, manual.Port));
        Assert.True(ProxyTargetRules.Allows(policy, granted.Host, granted.Port));
        Assert.False(ProxyTargetRules.Allows(policy, granted.Host, manual.Port));
        Assert.Single(Assert.Single(original.Proxies).Targets!.Destinations);

        var changed = Catalog([manual], path: "other-relay");
        var replaced = PackageUdpTargetCatalog.Apply(changed, overlay);
        Assert.False(ProxyTargetRules.Allows(Assert.Single(replaced.Proxies).Targets, granted.Host, granted.Port));

        var revoked = PackageUdpTargetCatalog.Apply(original, null);
        Assert.True(ProxyTargetRules.Allows(Assert.Single(revoked.Proxies).Targets, manual.Host, manual.Port));
        Assert.False(ProxyTargetRules.Allows(Assert.Single(revoked.Proxies).Targets, granted.Host, granted.Port));
    }

    [Fact]
    public async Task IgnoresExpiredPackageOverlay()
    {
        var directory = Directory.CreateTempSubdirectory("proxy-udp-");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var path = Path.Combine(directory.FullName, PackageUdpTargetCatalog.FileName);
            var expires = now.AddSeconds(-1);
            var expired = new PackageUdpOverlay(1, expires, []);
            await ProxyCatalog.WriteAsync(path, expired, CancellationToken.None).ConfigureAwait(false);
            var logger = NullLogger.Instance;
            var overlay = await PackageUdpTargetCatalog.ReadAsync(directory.FullName, now, logger, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.Null(overlay);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PublishesStoredPackageGrantAndWithdrawsItsOverlay()
    {
        using var bench = new Bench();
        var store = new TransportProxyStore(bench.Db);
        var services = new ServiceCollection();
        services.AddSingleton(store);
        var provider = services.BuildServiceProvider();
        await using var disposal = provider.ConfigureAwait(false);
        var directory = Directory.CreateTempSubdirectory("proxy-udp-publish-");
        try
        {
            var time = TimeProvider.System;
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var publisher = new PackageUdpTargets(time, NullLogger<PackageUdpTargets>.Instance, scopes, directory.FullName);
            var baseline = new ProxyDestination("manual.example", 51820);
            var catalog = Catalog([baseline]);
            var choices = PackageUdpTargetCatalog.Choices(catalog, new HashSet<long> { 1 });
            var choice = Assert.Single(choices);
            var status = Path.Combine(directory.FullName, "status.json");
            var now = time.GetUtcNow();
            var snapshot = new { Updated = now, UdpTargets = choices };
            await ProxyCatalog.WriteAsync(status, snapshot, CancellationToken.None).ConfigureAwait(false);

            var federation = new FederationStore(bench.Db);
            var peer = Guid.NewGuid();
            var link = new FederationCredentials("test-link", [1]);
            var joined = await federation.AddPeerAsync(peer, "https://peer.example/", "[]", now, CancellationToken.None, link)
                .ConfigureAwait(false);
            Assert.True(joined);
            var allowed = new ProxyDestination("peer.example", 51821);
            var error = await store.AddPackageUdpTargetGrantAsync(choice.Id, choice.Key, choice.Manual, peer, link.LinkId,
                [allowed], CancellationToken.None).ConfigureAwait(false);
            Assert.Null(error);
            await publisher.PublishAsync(CancellationToken.None).ConfigureAwait(false);

            var appliedAt = time.GetUtcNow();
            var overlay = await PackageUdpTargetCatalog.ReadAsync(directory.FullName, appliedAt, NullLogger.Instance, CancellationToken.None)
                .ConfigureAwait(false);
            var entries = Assert.IsType<PackageUdpOverlay>(overlay).Proxies;
            var entry = Assert.Single(entries);
            Assert.Equal(allowed with { AllowAnonymous = false }, Assert.Single(entry.Destinations));

            var revoked = await federation.RevokePeerAsync(peer, CancellationToken.None).ConfigureAwait(false);
            Assert.True(revoked);
            await publisher.PublishAsync(CancellationToken.None).ConfigureAwait(false);
            var overlayFile = Path.Combine(directory.FullName, PackageUdpTargetCatalog.FileName);
            var exists = File.Exists(overlayFile);
            Assert.False(exists);
            Assert.Equal(baseline, Assert.Single(choice.Manual.Destinations));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static ProxyCatalog Catalog(ProxyDestination[] destinations, string path = "relay")
    {
        var policy = new ProxyTargets(true, destinations);
        var proxy = new ProxyServiceEntry(1, "test", "websocket", "proxy.example", 443, path, ["fixture"], Targets: policy);
        return new ProxyCatalog(1, [proxy]);
    }
}
