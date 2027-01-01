using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class ProxyUdpTargetGrantTests
{
    [Fact]
    public async Task RevokingOnePeerKeepsManualAndOtherPeerDestinations()
    {
        using var bench = new Bench();
        var store = new TransportProxyStore(bench.Db);
        var manual = new ProxyTargets(true, [new("shared.example", 51820)]);
        var proxy = await store.SaveAsync(0, Draft(manual), default).ConfigureAwait(false);
        var first = await PeerAsync(bench, "first", "first-link").ConfigureAwait(false);
        var second = await PeerAsync(bench, "second", "second-link").ConfigureAwait(false);
        var firstTargets = new ProxyDestination[] { new("SHARED.EXAMPLE.", 51820), new("first.example", 51821) };
        var secondTargets = new ProxyDestination[] { new("shared.example", 51820), new("second.example", 51822) };

        Assert.Null(await store.AddUdpTargetGrantAsync(proxy.Id, first.Id, first.LinkId!, firstTargets, default).ConfigureAwait(false));
        Assert.Null(await store.AddUdpTargetGrantAsync(proxy.Id, first.Id, first.LinkId!, firstTargets, default).ConfigureAwait(false));
        Assert.Null(await store.AddUdpTargetGrantAsync(proxy.Id, second.Id, second.LinkId!, secondTargets, default).ConfigureAwait(false));

        var sources = await store.ListUdpTargetGrantsAsync([proxy.Id], default).ConfigureAwait(false);
        Assert.Equal(4, sources.Count);
        Assert.Contains(sources, row => row.ServerId == first.Id && row.Host == "shared.example"
            && row.Address == "https://first.example/");
        var combined = await store.TargetsAsync(proxy, default).ConfigureAwait(false);
        Assert.Equal(3, combined!.Destinations.Count);
        Assert.True(ProxyTargetRules.AllowsAnonymous(combined, "shared.example", 51820, true));
        Assert.False(ProxyTargetRules.AllowsAnonymous(combined, "first.example", 51821, true));

        var federation = new FederationStore(bench.Db);
        Assert.True(await federation.RevokePeerAsync(first.Id, default).ConfigureAwait(false));
        var effective = await store.TargetsAsync(proxy, default).ConfigureAwait(false);
        Assert.True(ProxyTargetRules.Allows(effective, "shared.example", 51820));
        Assert.True(ProxyTargetRules.Allows(effective, "second.example", 51822));
        Assert.False(ProxyTargetRules.Allows(effective, "first.example", 51821));
        Assert.Equal("federation-policy-changed",
            await store.AddUdpTargetGrantAsync(proxy.Id, first.Id, first.LinkId!, firstTargets, default).ConfigureAwait(false));

        Assert.True(await federation.RevokePeerAsync(second.Id, default).ConfigureAwait(false));
        var preserved = await store.TargetsAsync(proxy, default).ConfigureAwait(false);
        Assert.Equal(new ProxyDestination("shared.example", 51820), Assert.Single(preserved!.Destinations));
        var held = await store.FindAsync(proxy.Id, default).ConfigureAwait(false);
        Assert.Equal(proxy.TargetsJson, held!.TargetsJson);
    }

    [Fact]
    public async Task LocalAndLinkedDestinationsShareTheLimitWithoutChangingManualMode()
    {
        using var bench = new Bench();
        var config = ConfigDefaults.Fresh("local") with { Host = "local.example", ListenPort = 45120 };
        var created = await bench.Configs.AddAsync(config, default).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var store = new TransportProxyStore(bench.Db);
        var proxy = await store.SaveAsync(0, Draft(ProxyTargetRules.LocalOnly), default).ConfigureAwait(false);
        var peer = await PeerAsync(bench, "remote", "remote-link").ConfigureAwait(false);
        var local = await store.TargetsAsync(proxy, default).ConfigureAwait(false);
        Assert.True(ProxyTargetRules.Allows(local, "local.example", 45120));
        var available = ProxyTargetRules.Maximum - local!.Destinations.Count;
        var proposed = Enumerable.Range(1, available).Select(port => new ProxyDestination("remote.example", port)).ToArray();

        Assert.Null(await store.AddUdpTargetGrantAsync(proxy.Id, peer.Id, peer.LinkId!, proposed, default).ConfigureAwait(false));
        var effective = await store.TargetsAsync(proxy, default).ConfigureAwait(false);
        Assert.Equal(ProxyTargetRules.Maximum, effective!.Destinations.Count);
        Assert.True(ProxyTargetRules.Allows(effective, "local.example", 45120));
        Assert.False(ProxyTargetRules.Allows(effective, "unselected.example", 51820));
        Assert.Equal("proxy-udp-target-limit",
            await store.CheckUdpTargetGrantAsync(proxy.Id, [new("overflow.example", 51820)], default).ConfigureAwait(false));
        Assert.Equal("proxy-udp-target-limit",
            await store.AddUdpTargetGrantAsync(proxy.Id, peer.Id, peer.LinkId!, [new("overflow.example", 51820)], default).ConfigureAwait(false));

        var unrestricted = Draft(new ProxyTargets(false, []));
        var error = await Assert.ThrowsAsync<ProxyUdpTargetPolicyException>(
            () => store.SaveAsync(proxy.Id, unrestricted, default)).ConfigureAwait(false);
        Assert.Equal("proxy-udp-target-unavailable", error.Code);
        var fullManual = Enumerable.Range(1, ProxyTargetRules.Maximum).Select(port => new ProxyDestination("manual.example", port)).ToArray();
        var tooMany = Draft(new ProxyTargets(true, fullManual));
        var limit = await Assert.ThrowsAsync<ProxyUdpTargetPolicyException>(
            () => store.SaveAsync(proxy.Id, tooMany, default)).ConfigureAwait(false);
        Assert.Equal("proxy-udp-target-limit", limit.Code);

        var held = await store.FindAsync(proxy.Id, default).ConfigureAwait(false);
        Assert.Equal("local", ProxyTargetRules.Mode(ProxyTargetRules.Read(held!.TargetsJson)));
    }

    [Fact]
    public async Task StandaloneAndEmbeddedGrantKeysRemainIndependent()
    {
        using var bench = new Bench();
        var store = new TransportProxyStore(bench.Db);
        var manual = new ProxyTargets(true, [new("manual.example", 51820)]);
        var proxy = await store.SaveAsync(0, Draft(manual), default).ConfigureAwait(false);
        var peer = await PeerAsync(bench, "remote", "remote-link").ConfigureAwait(false);
        var targets = new ProxyDestination[] { new("shared.example", 51820) };
        const string key = "package-endpoint-1";
        Assert.Null(await store.AddUdpTargetGrantAsync(proxy.Id, peer.Id, peer.LinkId!, targets, default).ConfigureAwait(false));
        Assert.Null(await store.CheckPackageUdpTargetGrantAsync(proxy.Id, key, manual, targets, default).ConfigureAwait(false));
        Assert.Null(await store.AddPackageUdpTargetGrantAsync(proxy.Id, key, manual, peer.Id, peer.LinkId!, targets, default).ConfigureAwait(false));
        Assert.Null(await store.AddPackageUdpTargetGrantAsync(proxy.Id, key, manual, peer.Id, peer.LinkId!, targets, default).ConfigureAwait(false));
        Assert.Equal("proxy-udp-target-unavailable",
            await store.CheckPackageUdpTargetGrantAsync(proxy.Id, key, ProxyTargetRules.LocalOnly, targets, default).ConfigureAwait(false));
        Assert.Equal("proxy-udp-target-unavailable",
            await store.CheckPackageUdpTargetGrantAsync(proxy.Id, key, new ProxyTargets(false, []), targets, default).ConfigureAwait(false));
        Assert.Single(await store.ListUdpTargetGrantsAsync([proxy.Id], default).ConfigureAwait(false));
        var package = Assert.Single(await store.ListPackageUdpTargetGrantsAsync(default).ConfigureAwait(false));
        Assert.Equal(key, package.ProxyKey);

        await store.RemoveAsync(proxy.Id, default).ConfigureAwait(false);
        Assert.Empty(await store.ListUdpTargetGrantsAsync([proxy.Id], default).ConfigureAwait(false));
        Assert.Equal(package, Assert.Single(await store.ListPackageUdpTargetGrantsAsync(default).ConfigureAwait(false)));

        peer.RemoteBlock = "remote-disabled";
        await bench.Db.SaveChangesAsync().ConfigureAwait(false);
        Assert.Empty(await store.ListPackageUdpTargetGrantsAsync(default).ConfigureAwait(false));
        Assert.Equal("federation-policy-changed",
            await store.AddPackageUdpTargetGrantAsync(proxy.Id, key, manual, peer.Id, peer.LinkId!, targets, default).ConfigureAwait(false));
    }

    private static TransportProxyEntity Draft(ProxyTargets manual) => new()
    {
        Name = "relay",
        Host = "proxy.example",
        Port = 443,
        Path = "relay",
        TargetsJson = ProxyTargetRules.Write(manual),
    };

    private static async Task<FederationPeerEntity> PeerAsync(Bench bench, string name, string linkId)
    {
        var peer = new FederationPeerEntity
        {
            Id = Guid.NewGuid(),
            HttpsAddress = $"https://{name}.example/",
            RolesJson = "[]",
            LinkId = linkId,
            PeerKey = [1],
        };
        bench.Db.Add(peer);
        await bench.Db.SaveChangesAsync().ConfigureAwait(false);
        return peer;
    }
}
