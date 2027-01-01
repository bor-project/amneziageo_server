using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Tests;

public sealed partial class FederationNodesTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UdpInvitationPreviewsAndAppliesOnlySelectedTargets(bool package)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Node("a", "amnezia");
        using var relay = new Node("b", "proxy");
        await ConnectAsync(source, relay, ct).ConfigureAwait(false);
        var proxyId = package ? -7 : await relay.UdpTargets.AddProxyAsync(ct).ConfigureAwait(false);
        var invitation = await InviteUdpAsync(source, ct).ConfigureAwait(false);
        var inspect = new FederationInspectRequest(invitation);
        var preview = await relay.Pairing.InspectAsync(inspect, ct).ConfigureAwait(false);
        Assert.Equal(200, preview.Status);
        Assert.Empty(preview.Data!.Roles);
        var expected = new ProxyDestination[] { new("first.example.test", 41411), new("second.example.test", 41412) };
        Assert.Equal(expected, preview.Data.UdpTargets);

        var sourcePeers = await source.Store.ListPeersAsync(ct).ConfigureAwait(false);
        var relayPeers = await relay.Store.ListPeersAsync(ct).ConfigureAwait(false);
        var before = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Empty(sourcePeers);
        Assert.Empty(relayPeers);
        Assert.Empty(before);

        var roles = Array.Empty<FederationRole>();
        var request = new FederationPairRequest(invitation, relay.Address, roles, proxyId);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await cancelled.CancelAsync().ConfigureAwait(false);
        var cancelledToken = cancelled.Token;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => relay.Pairing.PairAsync(request, cancelledToken))
            .ConfigureAwait(false);
        Assert.DoesNotContain("udp-accept", relay.Calls);

        var linked = await relay.Pairing.PairAsync(request, ct).ConfigureAwait(false);
        var repeated = await relay.Pairing.PairAsync(request, ct).ConfigureAwait(false);
        Assert.Equal(200, linked.Status);
        Assert.Equal(200, repeated.Status);
        Assert.Empty(repeated.Data!.Roles);
        var grants = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Equal(2, grants.Count);
        Assert.All(grants, one => Assert.Equal(source.Id, one.ServerId));
        var granted = grants.Select(one => new ProxyDestination(one.Host, one.Port));
        Assert.Equal(expected, granted);

        var now = DateTimeOffset.UtcNow;
        var dueChecks = await relay.Store.DueChecksAsync(now, 10, ct).ConfigureAwait(false);
        var dueExchanges = await relay.Store.DueExchangesAsync(now, 10, ct).ConfigureAwait(false);
        Assert.Contains(source.Id, dueChecks);
        Assert.Empty(dueExchanges);

        var sourceState = await source.Store.FindExchangeAsync(relay.Id, ct).ConfigureAwait(false);
        Assert.NotNull(sourceState);
        var sourcePairedAt = sourceState.Peer.PairedUtc;
        var disabled = await source.Store.SetEnabledAsync(relay.Id, sourcePairedAt, false, ct).ConfigureAwait(false);
        Assert.True(disabled);
        await relay.Check.CheckAsync(source.Id, ct, scheduled: true).ConfigureAwait(false);
        var paused = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Empty(paused);
        Assert.Equal(1, relay.UdpTargets.Reconciles);

        var enabled = await source.Store.SetEnabledAsync(relay.Id, sourcePairedAt, true, ct).ConfigureAwait(false);
        Assert.True(enabled);
        await relay.Check.CheckAsync(source.Id, ct, scheduled: true).ConfigureAwait(false);
        var restored = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Equal(2, restored.Count);
        Assert.Equal(2, relay.UdpTargets.Reconciles);

        var removed = await source.Store.RevokePeerAsync(relay.Id, ct).ConfigureAwait(false);
        Assert.True(removed);
        await relay.Check.CheckAsync(source.Id, ct, scheduled: true).ConfigureAwait(false);
        var revoked = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Empty(revoked);
        Assert.Equal(3, relay.UdpTargets.Reconciles);
        var link = await relay.Store.FindExchangeAsync(source.Id, ct).ConfigureAwait(false);
        Assert.Equal("revoked", link!.Link.Status);
    }

    [Fact]
    public async Task UdpInvitationPreservesTheExistingLinkAndRejectsTamperedOrReplayedProofs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Node("a", "amnezia");
        using var relay = new Node("b", "proxy");
        await ConnectAsync(source, relay, ct).ConfigureAwait(false);
        var role = new FederationRole("amnezia", "send");
        var oldInvitation = await source.InviteAsync(role, ct).ConfigureAwait(false);
        var ordinaryRoles = new FederationRole[] { new("amnezia", "receive") };
        var ordinary = new FederationPairRequest(oldInvitation, relay.Address, ordinaryRoles);
        var oldPair = await relay.Pairing.PairAsync(ordinary, ct).ConfigureAwait(false);
        Assert.Equal(200, oldPair.Status);
        var prior = await relay.Store.FindExchangeAsync(source.Id, ct).ConfigureAwait(false);
        var priorIssuer = await source.Store.FindExchangeAsync(relay.Id, ct).ConfigureAwait(false);
        Assert.NotNull(prior);
        Assert.NotNull(priorIssuer);

        var proxyId = await relay.UdpTargets.AddProxyAsync(ct).ConfigureAwait(false);
        var invitation = await InviteUdpAsync(source, ct).ConfigureAwait(false);
        var roles = Array.Empty<FederationRole>();
        var request = new FederationPairRequest(invitation, relay.Address, roles, proxyId);
        relay.ChangeUdpAccept = envelope =>
        {
            var signature = envelope.Document.Signature;
            var changed = (signature[0] == 'A' ? "B" : "A") + signature[1..];
            return envelope with { Document = envelope.Document with { Signature = changed } };
        };
        var tampered = await relay.Pairing.PairAsync(request, ct).ConfigureAwait(false);
        Assert.Equal(400, tampered.Status);
        var before = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Empty(before);
        relay.ChangeUdpAccept = null;

        FederationSignedMessage? original = null;
        relay.ChangeUdpReceipt = receipt => original = receipt;
        var applied = await relay.Pairing.PairAsync(request, ct).ConfigureAwait(false);
        Assert.Equal(200, applied.Status);
        Assert.NotNull(original);
        relay.ChangeUdpReceipt = _ => original!;
        var replay = await relay.Pairing.PairAsync(request, ct).ConfigureAwait(false);
        Assert.Equal(400, replay.Status);
        var saved = await relay.UdpTargets.GrantsAsync(proxyId, ct).ConfigureAwait(false);
        Assert.Equal(2, saved.Count);

        var after = await relay.Store.FindExchangeAsync(source.Id, ct).ConfigureAwait(false);
        var afterIssuer = await source.Store.FindExchangeAsync(relay.Id, ct).ConfigureAwait(false);
        Assert.NotNull(after);
        Assert.NotNull(afterIssuer);
        Assert.Equal(prior.Peer, after.Peer);
        Assert.Equal(prior.Credentials!.LinkId, after.Credentials!.LinkId);
        Assert.Equal(prior.Credentials.PeerKey, after.Credentials.PeerKey);
        Assert.Equal(prior.Policy.Roles, after.Policy.Roles);
        Assert.Equal(priorIssuer.Peer, afterIssuer.Peer);
        Assert.Equal(priorIssuer.Credentials!.LinkId, afterIssuer.Credentials!.LinkId);
        Assert.Equal(priorIssuer.Credentials.PeerKey, afterIssuer.Credentials.PeerKey);
    }

    private static async Task<string> InviteUdpAsync(Node source, CancellationToken ct)
    {
        var roles = Array.Empty<FederationRole>();
        var interfaces = new long[] { 2, 1 };
        var request = new FederationInvitationRequest(source.Address, roles, interfaces);
        var invitation = await source.Pairing.InviteAsync(request, ct).ConfigureAwait(false);
        Assert.Equal(200, invitation.Status);
        return invitation.Data!.Invitation;
    }

    private sealed class UdpTargetFixture : IFederationUdpTargets, IFederationUdpTargetAccessChanges
    {
        private const string PackageKey = "fixture-package";
        private static readonly ProxyDestination[] _manualTargets = [new("first.example.test", 41411)];
        private static readonly ProxyTargets _manual = new(true, _manualTargets);
        private readonly TransportProxyStore _store;

        /// <summary>
        /// ctor
        /// </summary>
        public UdpTargetFixture(AppDbContext db)
        {
            _store = new TransportProxyStore(db);
        }

        public int Reconciles { get; private set; }

        public async Task<long> AddProxyAsync(CancellationToken ct)
        {
            var targets = ProxyTargetRules.Write(_manual);
            var proxy = new TransportProxyEntity
            {
                Host = "relay.example.test", Name = "relay", Port = 443, Path = "relay", TargetsJson = targets,
            };
            var saved = await _store.SaveAsync(0, proxy, ct).ConfigureAwait(false);
            return saved.Id;
        }

        public Task<ProxyDestination[]?> OfferAsync(long[] interfaceIds, CancellationToken ct)
        {
            var available = new Dictionary<long, ProxyDestination>
            {
                [1] = new("FIRST.example.test.", 41411),
                [2] = new("second.example.test", 41412),
                [3] = new("unselected.example.test", 41413),
            };
            var targets = interfaceIds.All(available.ContainsKey) ? interfaceIds.Select(id => available[id]).ToArray() : null;
            return Task.FromResult(targets);
        }

        public Task<string?> CheckAsync(long proxyId, ProxyDestination[] targets, CancellationToken ct)
        {
            var id = Math.Abs(proxyId);
            return proxyId < 0
                ? _store.CheckPackageUdpTargetGrantAsync(id, PackageKey, _manual, targets, ct)
                : _store.CheckUdpTargetGrantAsync(id, targets, ct);
        }

        public Task<string?> GrantAsync(
            long proxyId,
            Guid peerId,
            string linkId,
            ProxyDestination[] targets,
            CancellationToken ct)
        {
            var id = Math.Abs(proxyId);
            return proxyId < 0
                ? _store.AddPackageUdpTargetGrantAsync(id, PackageKey, _manual, peerId, linkId, targets, ct)
                : _store.AddUdpTargetGrantAsync(id, peerId, linkId, targets, ct);
        }

        public Task<IReadOnlyList<ProxyUdpTargetGrantSource>> GrantsAsync(long proxyId, CancellationToken ct)
        {
            var ids = new[] { proxyId };
            return proxyId < 0 ? _store.ListPackageUdpTargetGrantsAsync(ct) : _store.ListUdpTargetGrantsAsync(ids, ct);
        }

        public Task ReconcileAsync()
        {
            Reconciles++;
            return Task.CompletedTask;
        }
    }
}
