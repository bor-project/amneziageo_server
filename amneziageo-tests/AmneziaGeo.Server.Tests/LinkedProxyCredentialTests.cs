using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class LinkedProxyCredentialTests
{
    private const string Sender = """[{"role":"proxy","direction":"send"}]""";
    private const string Receiver = """[{"role":"proxy","direction":"receive"}]""";
    private const string ManualHost = "vpn.example.test";
    private const int PublicPort = 45181;
    private const int ManualPort = 45182;
    private const int OtherPort = 45183;

    [Fact]
    public async Task QuicRulesKeepLinkedTokensBoundToTheAuthorizedHostAndPort()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var federation = new FederationStore(bench.Db, bench.Clock);
        var proxies = new TransportProxyStore(bench.Db);
        var proxy = await AddProxyAsync(proxies, ct).ConfigureAwait(false);
        var manual = await PairAsync(federation, bench.Clock.Now, "https://VPN.EXAMPLE.TEST.:8443/", "manual-link", ct)
            .ConfigureAwait(false);
        var invited = await PairAsync(federation, bench.Clock.Now, "https://panel.example.test/", "invited-link", ct)
            .ConfigureAwait(false);
        await PairAsync(federation, bench.Clock.Now, "https://vpn.example.test/", "receive-link", ct, Receiver)
            .ConfigureAwait(false);
        await PairAsync(federation, bench.Clock.Now, "https://vpn.example.test/", "unpublished-link", ct, publish: false)
            .ConfigureAwait(false);
        var grant = new ProxyDestination("tunnel.example.test", OtherPort);
        var added = await proxies.AddUdpTargetGrantAsync(proxy.Id, invited, "invited-link", [grant], ct).ConfigureAwait(false);
        Assert.Null(added);
        var held = new[] { proxy };
        var policies = await proxies.TargetsAsync(held, ct).ConfigureAwait(false);
        var reader = new LinkedProxyCredentials(federation, proxies);
        var offers = await reader.ReadAsync(held, policies, ct).ConfigureAwait(false);
        var scoped = Assert.Single(offers).Value;
        Assert.Equal(2, scoped.Length);
        var first = Assert.Single(scoped, entry => entry.Peer == manual);
        var second = Assert.Single(scoped, entry => entry.Peer == invited);
        Assert.Equal(new ProxyDestination(ManualHost, ManualPort), first.Target);
        Assert.Equal(grant, second.Target);
        Assert.True(Guid.TryParseExact(first.Credential, "D", out _));
        Assert.NotEqual(first.Credential, second.Credential);
        var repeated = await reader.ReadAsync(held, policies, ct).ConfigureAwait(false);
        Assert.Equal(scoped, repeated[proxy.Id]);

        var ordinary = Guid.NewGuid().ToString("D");
        var entry = new ProxyServiceEntry(proxy.Id, proxy.Name, proxy.Transport, proxy.Host, proxy.Port,
            proxy.Path, [ordinary], Targets: policies[proxy.Id]);
        var rules = QuicHost.Rules([entry], offers);
        var parts = rules.Split("  - name: ");
        var manualRule = Assert.Single(parts, rule => rule.Contains(first.Credential, StringComparison.Ordinal));
        var invitedRule = Assert.Single(parts, rule => rule.Contains(second.Credential, StringComparison.Ordinal));
        var ordinaryRule = Assert.Single(parts, rule => rule.Contains(ordinary, StringComparison.Ordinal));
        var anonymousRule = Assert.Single(parts, rule => rule.Contains("!NoAuthorization", StringComparison.Ordinal));
        Assert.Contains("!Authorization", manualRule);
        Assert.Contains("vpn\\.example\\.test", manualRule);
        Assert.Contains("\n          - 45182\n", manualRule);
        Assert.DoesNotContain("\n          - 45181\n", manualRule);
        Assert.DoesNotContain("\n          - 45183\n", manualRule);
        Assert.DoesNotContain("unrelated", manualRule);
        Assert.DoesNotContain("tunnel", manualRule);
        Assert.Contains("tunnel\\.example\\.test", invitedRule);
        Assert.Contains("\n          - 45183\n", invitedRule);
        Assert.DoesNotContain("\n          - 45182\n", invitedRule);
        Assert.Contains("\n          - 45182\n", ordinaryRule);
        Assert.Contains("\n          - 45183\n", ordinaryRule);
        Assert.Contains("\n          - 45181\n", anonymousRule);
        Assert.DoesNotContain("\n          - 45182\n", anonymousRule);
        Assert.DoesNotContain("\n          - 45183\n", anonymousRule);
    }

    [Fact]
    public async Task PackagedCredentialsMatchTheGrantedRouteAndRotateWhenItsIdentityChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var federation = new FederationStore(bench.Db, bench.Clock);
        var proxies = new TransportProxyStore(bench.Db);
        var manualPeer = await PairAsync(federation, bench.Clock.Now, "https://vpn.example.test/", "manual-link", ct)
            .ConfigureAwait(false);
        var invitedPeer = await PairAsync(federation, bench.Clock.Now, "https://panel.example.test/", "invited-link", ct)
            .ConfigureAwait(false);
        var direct = new ProxyDestination(ManualHost, ManualPort);
        var invited = new ProxyDestination("tunnel.example.test", OtherPort);
        var manual = new ProxyTargets(true, [direct]);
        var effective = new ProxyTargets(true, [direct, invited]);
        var route = new string('a', 64);
        var changedRoute = new string('b', 64);
        var added = await proxies.AddPackageUdpTargetGrantAsync(1, route, manual, invitedPeer, "invited-link", [invited], ct)
            .ConfigureAwait(false);
        Assert.Null(added);
        var key = new byte[32];
        var reader = new LinkedProxyCredentials(federation, proxies);
        var policy = new PackageLinkedProxyPolicy(1, route, manual, effective, false);
        var current = await reader.ReadPackageAsync([policy], key, ct).ConfigureAwait(false);
        var entries = Assert.Single(current).Value;
        var directOffer = Assert.Single(entries, item => item.Peer == manualPeer);
        Assert.Equal(direct, directOffer.Target);
        Assert.Contains(entries, item => item.Peer == invitedPeer && item.Target == invited);

        var changed = policy with { Key = changedRoute };
        var updated = await reader.ReadPackageAsync([changed], key, ct).ConfigureAwait(false);
        var updatedEntry = Assert.Single(Assert.Single(updated).Value);
        Assert.Equal(manualPeer, updatedEntry.Peer);
        Assert.Equal(direct, updatedEntry.Target);
        Assert.NotEqual(directOffer.Credential, updatedEntry.Credential);
    }

    [Theory]
    [InlineData("publication")]
    [InlineData("direction")]
    [InlineData("disable")]
    [InlineData("remote")]
    [InlineData("unauthorized")]
    [InlineData("revoke")]
    public async Task WithdrawalReconcilesAndRemovesManualCredentials(string action)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var runtime = new AccessChanges();
        var federation = new FederationStore(bench.Db, bench.Clock, udpAccess: runtime);
        var proxies = new TransportProxyStore(bench.Db);
        var proxy = await AddProxyAsync(proxies, ct).ConfigureAwait(false);
        var now = bench.Clock.Now;
        var peerId = await PairAsync(federation, now, "https://vpn.example.test/", "manual-link", ct).ConfigureAwait(false);
        Assert.Equal(1, runtime.Calls);
        var due = await federation.DueChecksAsync(now, 10, ct).ConfigureAwait(false);
        Assert.Contains(peerId, due);
        var held = new[] { proxy };
        var policies = await proxies.TargetsAsync(held, ct).ConfigureAwait(false);
        var reader = new LinkedProxyCredentials(federation, proxies);
        var before = await reader.ReadAsync(held, policies, ct).ConfigureAwait(false);
        var issued = Assert.Single(Assert.Single(before).Value);
        var state = await federation.FindExchangeAsync(peerId, ct).ConfigureAwait(false);
        Assert.NotNull(state);
        var probe = await federation.ProbeTargetAsync(peerId, ct).ConfigureAwait(false);
        Assert.NotNull(probe);
        Assert.True(probe.Consumer);
        var role = Assert.Single(state.Policy.Roles);
        var changed = action switch
        {
            "publication" => await federation.SetPeerPolicyAsync(peerId, issued.Link,
                state.Policy with { Roles = [role with { PublishToClients = false }] }, ct).ConfigureAwait(false),
            "direction" => await federation.SetPeerPolicyAsync(peerId, issued.Link,
                state.Policy with { Roles = [role with { SendCatalog = false }] }, ct).ConfigureAwait(false),
            "disable" => await federation.SetEnabledAsync(peerId, state.Peer.PairedUtc, false, ct).ConfigureAwait(false),
            "remote" => await federation.SaveCheckAsync(probe, "revoked", now, ct).ConfigureAwait(false),
            "unauthorized" => await WithdrawExchangeAsync().ConfigureAwait(false),
            "revoke" => await federation.RevokePeerAsync(peerId, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException()
        };
        Assert.True(changed);
        Assert.Equal(2, runtime.Calls);
        var after = await reader.ReadAsync(held, policies, ct).ConfigureAwait(false);
        Assert.Empty(after);

        async Task<bool> WithdrawExchangeAsync()
        {
            await federation.RecordExchangeAttemptAsync(peerId, issued.Link, now, "unauthorized", ct, state.Policy.Revision)
                .ConfigureAwait(false);
            var current = await federation.FindExchangeAsync(peerId, ct).ConfigureAwait(false);
            return current?.Error == "unauthorized";
        }
    }

    private static async Task<Guid> PairAsync(
        FederationStore federation,
        DateTimeOffset paired,
        string address,
        string link,
        CancellationToken ct,
        string roles = Sender,
        bool publish = true)
    {
        var id = Guid.NewGuid();
        var credentials = new FederationCredentials(link, [1]);
        var accepted = await federation.AddPeerAsync(id, address, roles, paired, ct, credentials, publish).ConfigureAwait(false);
        Assert.True(accepted);
        return id;
    }

    private static Task<TransportProxyEntity> AddProxyAsync(TransportProxyStore store, CancellationToken ct)
    {
        var destinations = new ProxyDestination[]
        {
            new(ManualHost, PublicPort) { AllowAnonymous = true },
            new(ManualHost, ManualPort) { AllowAnonymous = false },
            new("unrelated.example.test", OtherPort) { AllowAnonymous = false },
        };
        var selected = new ProxyTargets(true, destinations);
        var targets = ProxyTargetRules.Write(selected);
        var draft = new TransportProxyEntity
        {
            Name = "relay", Transport = "quic", Host = "proxy.example.test", Port = 443, Path = "relay", TargetsJson = targets,
        };
        return store.SaveAsync(0, draft, ct);
    }

    private sealed class AccessChanges : IFederationUdpTargetAccessChanges
    {
        internal int Calls { get; private set; }

        public Task ReconcileAsync()
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
