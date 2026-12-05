using System.Buffers.Text;
using System.Security.Cryptography;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Traffic;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class FederationReplicaFeeds(
    FederationStore store,
    ClientStore clients,
    ConfigStore configs,
    SubscriptionState subscriptions,
    SubscriptionFeed feed,
    TrafficLedger ledger) : IFederationReplicaSource
{
    public async Task<FederationReplicaDocument[]> BuildAsync(FederationExchangeState state, int version, CancellationToken ct)
    {
        if (state.Credentials is not { } link)
        {
            return [];
        }

        var replicas = new List<FederationReplicaDocument>();
        if (subscriptions.Current.IsEnabled && FederationReplicaSync.Direction(state) is ("send" or "both"))
        {
            await AddClientsAsync(replicas, state.Peer.Id, link.LinkId, "subscriptions", ct).ConfigureAwait(false);
            if (version >= FederationReplicaSync.ExpandedVersion)
            {
                await AddGroupsAsync(replicas, state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
            }
        }

        if (version >= FederationReplicaSync.ExpandedVersion
            && FederationReplicaSync.Direction(state, "configs") is ("send" or "both"))
        {
            await AddClientsAsync(replicas, state.Peer.Id, link.LinkId, "configs", ct).ConfigureAwait(false);
        }

        return [.. replicas];
    }

    private async Task AddClientsAsync(
        List<FederationReplicaDocument> replicas, Guid peerId, string linkId, string role, CancellationToken ct)
    {
        var grants = await store.GetReplicaGrantsAsync(peerId, linkId, ct, role).ConfigureAwait(false);
        var outgoing = new List<FederationReplicaDocument>(grants.Length);
        foreach (var grant in grants)
        {
            var member = await clients.FindAsync(grant.ClientId, ct).ConfigureAwait(false);
            if (member is null || !Matches(member, grant.SourceTokenHash) || ledger.IsSpent(member)
                || await configs.FindAsync(member.ConfigId, ct).ConfigureAwait(false) is not { } endpoint
                || !Eligible(member, endpoint, role))
            {
                continue;
            }

            var body = (await feed.ReplicaAsync(endpoint, member, ct).ConfigureAwait(false)).Body;
            if (body.Length > FederationReplicaSync.MaxDocumentBytes)
            {
                throw new InvalidDataException("A federated configuration exceeds the export limit.");
            }

            outgoing.Add(new FederationReplicaDocument(Base64Url.EncodeToString(grant.TokenHash), body,
                role == "configs" ? [member.Id] : null, role == "configs" ? role : null));
        }

        var current = await store.GetReplicaGrantsAsync(peerId, linkId, ct, role).ConfigureAwait(false);
        AddCurrent(replicas, outgoing, current.Select(item => item.TokenHash));
    }

    private async Task AddGroupsAsync(List<FederationReplicaDocument> replicas, Guid peerId, string linkId, CancellationToken ct)
    {
        var grants = await store.GetReplicaGroupGrantsAsync(peerId, linkId, ct).ConfigureAwait(false);
        var outgoing = new List<FederationReplicaDocument>(grants.Length);
        var endpoints = await configs.ListAsync(ct).ConfigureAwait(false);
        foreach (var grant in grants)
        {
            var anchor = await clients.FindAsync(grant.AnchorClientId, ct).ConfigureAwait(false);
            if (anchor is null || !Matches(anchor, grant.SourceTokenHash))
            {
                var active = await store.GetReplicaGroupGrantsAsync(peerId, linkId, ct).ConfigureAwait(false);
                if (active.Any(item => item.Id == grant.Id))
                {
                    throw new InvalidDataException("A federated subscription changed during export.");
                }

                continue;
            }

            var members = await clients.SubscribedAsync(anchor.SubscriptionId, ct).ConfigureAwait(false);
            if (members.Count > FederationStore.MaxReplicaMembers)
            {
                throw new InvalidDataException("A federated subscription has too many configurations.");
            }

            var ids = new List<long>(members.Count);
            var links = new List<string>(members.Count);
            var bytes = 0;
            var copies =
                from endpoint in endpoints
                join member in members on endpoint.Id equals member.ConfigId
                where Eligible(member, endpoint) && !ledger.IsSpent(member)
                select (endpoint, member);
            foreach (var (endpoint, member) in copies)
            {
                var config = await feed.ReplicaAsync(endpoint, member, ct).ConfigureAwait(false);
                var profile = config.Links.Single();
                bytes += profile.Length + (links.Count > 0 ? 1 : 0);
                if (bytes > FederationReplicaSync.MaxDocumentBytes / 4 * 3)
                {
                    throw new InvalidDataException("A federated subscription exceeds the export limit.");
                }

                ids.Add(member.Id);
                links.Add(profile);
            }

            if (links.Count > 0)
            {
                var confirm = await clients.SubscribedAsync(anchor.SubscriptionId, ct).ConfigureAwait(false);
                if (!members.Select(item => (item.Id, item.UpdatedUtc)).SequenceEqual(confirm.Select(item => (item.Id, item.UpdatedUtc))))
                {
                    throw new InvalidDataException("A federated subscription changed during export.");
                }

                var body = new ClientFeed(links, 0, 0, 0).Body;
                outgoing.Add(new FederationReplicaDocument(Base64Url.EncodeToString(grant.TokenHash), body, [.. ids]));
            }
        }

        var current = await store.GetReplicaGroupGrantsAsync(peerId, linkId, ct).ConfigureAwait(false);
        AddCurrent(replicas, outgoing, current.Select(item => item.TokenHash));
    }

    internal static bool Eligible(TunnelClient client, ServerConfig endpoint, string role = "subscriptions") =>
        client.IsEnabled && endpoint.IsEnabled && client.ConfigId == endpoint.Id
        && (role == "configs" || ClientRules.IsSubscription(client.SubscriptionId)) && Curve25519.IsKey(client.PrivateKey)
        && EligibleHost(endpoint.Host) && Curve25519.IsKey(endpoint.PublicKey) && endpoint.ListenPort is > 0 and <= 65535;

    internal static bool EligibleHost(string host) => FederationReplicaFormat.EligibleHost(host);

    internal static bool ValidBody(string? body) => FederationReplicaFormat.ValidBody(body);

    internal static string? Link(string? body) => FederationReplicaFormat.Link(body);

    private static bool Matches(TunnelClient item, byte[] fingerprint) =>
        CryptographicOperations.FixedTimeEquals(fingerprint, RefreshTokenStore.Fingerprint(item.SubscriptionId));

    private static void AddCurrent(List<FederationReplicaDocument> destination, IEnumerable<FederationReplicaDocument> outgoing, IEnumerable<byte[]> hashes)
    {
        var allowed = hashes.Select(hash => Base64Url.EncodeToString(hash)).ToHashSet(StringComparer.Ordinal);
        destination.AddRange(outgoing.Where(item => allowed.Contains(item.TokenHash)));
    }
}
