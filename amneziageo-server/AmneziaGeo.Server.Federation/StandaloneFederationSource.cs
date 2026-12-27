using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class StandaloneFederationSource : IFederationCatalogSource, IFederationAvailability, IFederationReplicaSource
{
    private readonly StandaloneFederationOptions _options;
    private readonly SubscriptionSettings _listener;
    private readonly SubscriptionPublications _publications;
    private readonly StandaloneFederationGrants _grants;
    private readonly TimeProvider _time;

    /// <summary>
    /// ctor
    /// </summary>
    public StandaloneFederationSource(
        StandaloneFederationOptions options,
        SubscriptionSettings listener,
        SubscriptionPublications publications,
        StandaloneFederationGrants grants,
        TimeProvider time)
    {
        _options = options;
        _listener = listener;
        _publications = publications;
        _grants = grants;
        _time = time;
    }

    Task<string[]> IFederationAvailability.ReadAsync(CancellationToken ct) =>
        Task.FromResult<string[]>(FederationProtocol.Known(_options.Role) ? [_options.Role] : []);

    Task<FederationCatalog[]> IFederationCatalogSource.ReadAsync(IEnumerable<string> roles, CancellationToken ct) =>
        Task.FromResult(roles.Select(role => role == _options.Role && _options.IsEnabled
            ? new FederationCatalog(role, true, [new FederationCatalogItem("service", Port: _listener.Port)])
            : new FederationCatalog(role, false, [])).ToArray());

    public async Task<FederationReplicaDocument[]> BuildAsync(FederationExchangeState state, int version, CancellationToken ct)
    {
        if (state.Credentials is not { } link || !_options.IsEnabled
            || !FederationReplicaSync.SupportsPublic(version) || _options.Role != "subscriptions")
        {
            return [];
        }

        var full = FederationReplicaSync.CanSendOriginals(state, _options.Role);
        var publicOnly = FederationReplicaSync.CanSendPublic(state, _options.Role);
        var rows = await ReadGrantsAsync(state.Peer.Id, link.LinkId, full, publicOnly, ct).ConfigureAwait(false);
        var documents = new List<FederationReplicaDocument>(rows.Length);
        var sources = new Dictionary<string, SubscriptionPublication?>(StringComparer.Ordinal);
        foreach (var grant in rows)
        {
            if (!sources.TryGetValue(grant.PublicationId, out var publication))
            {
                publication = await _publications.ReadPublicationAsync(grant.PublicationId, ct).ConfigureAwait(false);
                sources.Add(grant.PublicationId, publication);
            }

            if (publication is not { IsEnabled: true } || publication.ExpiresAt <= _time.GetUtcNow()
                || version < FederationReplicaSync.XrayVersion && publication.ExpiresAt is not null)
            {
                continue;
            }

            if (Document(grant.TokenHash, publication, grant.PublicOnly, version) is { } document)
            {
                documents.Add(document);
            }
        }

        if (documents.Count == 0)
        {
            return [];
        }

        var current = await ReadGrantsAsync(state.Peer.Id, link.LinkId, full, publicOnly, ct).ConfigureAwait(false);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var grant in current)
        {
            if (!sources.TryGetValue(grant.PublicationId, out var saved) || saved is null)
            {
                continue;
            }

            var publication = await _publications.ReadPublicationAsync(grant.PublicationId, ct).ConfigureAwait(false);
            if (publication?.Version != saved.Version)
            {
                throw new InvalidDataException("A federated publication changed during export.");
            }

            if (publication.ExpiresAt is null || publication.ExpiresAt > _time.GetUtcNow())
            {
                allowed.Add(grant.TokenHash);
            }
        }

        return [.. documents.Where(item => allowed.Contains(item.TokenHash))];
    }

    private async Task<StandaloneFederationGrant[]> ReadGrantsAsync(
        Guid peerId,
        string linkId,
        bool full,
        bool publicOnly,
        CancellationToken ct)
    {
        var originals = full ? await _grants.ReadAsync(peerId, linkId, ct).ConfigureAwait(false) : [];
        var views = publicOnly ? await _grants.ReadAsync(peerId, linkId, ct, publicOnly: true).ConfigureAwait(false) : [];
        return [.. originals, .. views];
    }

    internal static FederationReplicaDocument? Document(
        string tokenHash,
        SubscriptionPublication publication,
        bool publicOnly,
        int version = FederationReplicaSync.XrayVersion)
    {
        if (publication.Configs.Count > FederationStore.MaxReplicaMembers)
        {
            throw new InvalidDataException("A federated publication contains too many AmneziaWG profiles.");
        }

        var awg = publication.Configs;
        if (publication.Order is { } order)
        {
            var byId = awg.ToDictionary(sheet => ConfigItems.Id(sheet.MemberId), StringComparer.Ordinal);
            awg = [.. order.Where(byId.ContainsKey).Select(id => byId[id])];
        }

        var source = AwgDocument(tokenHash, awg, publicOnly);
        if (version < FederationReplicaSync.XrayVersion || publication.Format != SubscriptionPublication.CurrentFormat)
        {
            return source.Body is null && source.PublicProfiles is null ? null : source;
        }

        return FederationXrayReplica.WithProfiles(source, publication.Xray ?? [], publicOnly, publication.ExpiresAt, publication.Order);
    }

    private static FederationReplicaDocument AwgDocument(string tokenHash, IReadOnlyList<ClientSheet> configs, bool publicOnly)
    {
        if (configs.Count == 0)
        {
            return new FederationReplicaDocument(tokenHash);
        }

        if (publicOnly)
        {
            var profiles = new List<FederationPublicProfile>(configs.Count);
            foreach (var item in configs)
            {
                if (FederationPublicProfile.FromLink(item.MemberId, item.Link) is not { } profile)
                {
                    throw new InvalidDataException("A federated publication contains an invalid AmneziaWG configuration.");
                }

                profiles.Add(profile);
            }

            var document = new FederationReplicaDocument(tokenHash, null, PublicProfiles: [.. profiles]);
            return FederationReplicaSync.ValidPublicDocument(document) ? document
                : throw new InvalidDataException("A federated public configuration exceeds the export limit.");
        }

        var links = configs.Select(item => item.Link).ToArray();
        var feed = new ClientFeed(links, 0, 0, 0);
        var members = configs.Select(item => item.MemberId).ToArray();
        var body = feed.Body;
        return FederationReplicaFormat.Links(body, members) is null
            ? throw new InvalidDataException("A federated publication contains an invalid or oversized AmneziaWG configuration.")
            : new FederationReplicaDocument(tokenHash, body, members);
    }
}
