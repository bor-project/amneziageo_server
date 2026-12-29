using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class FederationAccessChangesTests
{
    private const string Roles = """[{"role":"amnezia","direction":"receive"},{"role":"updates","direction":"receive"}]""";
    private const string Link = "peer-link";

    [Theory]
    [InlineData("policy")]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("remote-disabled")]
    [InlineData("remote-revoked")]
    [InlineData("unauthorized")]
    public async Task RevocationCommitsBeforeReconciliationAndWaitsForIt(string action)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var changes = new AccessChanges();
        var store = new FederationStore(bench.Db, bench.Clock, changes);
        var now = bench.Clock.Now;
        var peer = await AddPeerAsync(store, now, ct).ConfigureAwait(false);
        var target = await store.ProbeTargetAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(target);
        var initial = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(initial);
        var connection = new OutboundConfig
        {
            Name = "xray0",
            Kind = OutboundKind.Xray,
            Host = "vpn.example.test",
            Port = 443,
            Mtu = 1400,
            Probe = ProbeDefaults.Address,
            ProbeEvery = ProbeDefaults.Every,
            XrayCredential = "protected-profile",
            XrayPeer = peer,
            XrayPeerLink = Link
        };
        var added = await bench.Outbounds.AddAsync(connection, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var id = added.Record!.Id;
        await CheckAccessAsync(true).ConfigureAwait(false);

        var operation = ChangeAsync(false);
        try
        {
            var started = changes.Started.Task;
            var first = await Task.WhenAny(started, operation).ConfigureAwait(false);
            Assert.Same(started, first);
            var notified = await started.ConfigureAwait(false);
            Assert.Equal(peer, notified);
            Assert.False(operation.IsCompleted);
            await CheckAccessAsync(false).ConfigureAwait(false);
            Assert.False(operation.IsCompleted);
        }
        finally
        {
            changes.Resume.TrySetResult();
        }
        await operation.ConfigureAwait(false);
        await ChangeAsync(true).ConfigureAwait(false);
        Assert.Equal(1, changes.Calls);
        await CheckAccessAsync(false).ConfigureAwait(false);

        async Task CheckAccessAsync(bool expected)
        {
            using var scope = bench.Scopes.CreateScope();
            var outbounds = scope.ServiceProvider.GetRequiredService<OutboundStore>();
            var current = await outbounds.FindAsync(id, ct).ConfigureAwait(false);
            Assert.NotNull(current);
            Assert.Equal(expected, current.XrayAllowed);
        }

        async Task ChangeAsync(bool stale)
        {
            var paired = stale ? now.AddMinutes(-1) : now;
            var expected = !stale;
            if (action == "unauthorized")
            {
                var revision = stale ? target.Revision + 1 : target.Revision;
                await store.RecordExchangeAttemptAsync(peer, Link, now, action, ct, revision).ConfigureAwait(false);
                return;
            }

            var policy = DisableReception(initial.Policy, "amnezia");
            var result = action switch
            {
                "policy" => await store.SetPeerPolicyAsync(peer, Link, policy, ct).ConfigureAwait(false),
                "disable" => await store.SetEnabledAsync(peer, paired, false, ct).ConfigureAwait(false),
                "remove" => await store.RevokePeerAsync(peer, ct, paired).ConfigureAwait(false),
                "remote-disabled" => await store.SaveCheckAsync(target, "disabled", now, ct).ConfigureAwait(false),
                "remote-revoked" => await store.SaveCheckAsync(target, "revoked", now, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException()
            };
            Assert.Equal(expected, result);
        }
    }

    [Fact]
    public async Task UnrelatedPolicyAndOfflineProbeKeepTheCurrentPath()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var changes = new AccessChanges();
        changes.Resume.TrySetResult();
        var store = new FederationStore(bench.Db, bench.Clock, changes);
        var now = bench.Clock.Now;
        var peer = await AddPeerAsync(store, now, ct).ConfigureAwait(false);
        var initial = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(initial);
        var policy = DisableReception(initial.Policy, "updates");
        var saved = await store.SetPeerPolicyAsync(peer, Link, policy, ct).ConfigureAwait(false);
        Assert.True(saved);
        var target = await store.ProbeTargetAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(target);
        var checkedPeer = await store.SaveCheckAsync(target, "offline", now, ct).ConfigureAwait(false);
        Assert.True(checkedPeer);
        await store.RecordExchangeAttemptAsync(peer, Link, now, "unavailable", ct).ConfigureAwait(false);
        Assert.Equal(0, changes.Calls);
    }

    private static FederationPeerPolicy DisableReception(FederationPeerPolicy policy, string role)
    {
        var roles = policy.Roles.Select(item => item.Role == role ? item with { ReceiveEnabled = false } : item).ToArray();
        return policy with { Roles = roles };
    }

    private static async Task<Guid> AddPeerAsync(
        FederationStore store,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var peer = Guid.NewGuid();
        var credentials = new FederationCredentials(Link, [1]);
        var paired = await store.AddPeerAsync(peer, "https://issuer.example.test/", Roles, now, ct, credentials)
            .ConfigureAwait(false);
        Assert.True(paired);
        return peer;
    }

    private sealed class AccessChanges : IFederationAccessChanges
    {
        internal TaskCompletionSource<Guid> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls { get; private set; }

        public Task ReconcileAsync(Guid peerId)
        {
            Calls++;
            Started.TrySetResult(peerId);
            return Resume.Task;
        }
    }
}
