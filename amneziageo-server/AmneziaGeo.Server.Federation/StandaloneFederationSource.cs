using System.Text.Json;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class StandaloneFederationSource(
    StandaloneFederationOptions options, SubscriptionSettings listener, SubscriptionPublications publications, StandaloneFederationGrants grants)
    : IFederationCatalogSource, IFederationAvailability, IFederationReplicaSource
{
    Task<string[]> IFederationAvailability.ReadAsync(CancellationToken ct) =>
        Task.FromResult<string[]>(options.IsEnabled ? [options.Role] : []);

    Task<FederationCatalog[]> IFederationCatalogSource.ReadAsync(IEnumerable<string> roles, CancellationToken ct) =>
        Task.FromResult(roles.Select(role => role == options.Role && options.IsEnabled
            ? new FederationCatalog(role, true, [new FederationCatalogItem("service", Port: listener.Port)])
            : new FederationCatalog(role, false, [])).ToArray());

    public async Task<FederationReplicaDocument[]> BuildAsync(FederationExchangeState state, int version, CancellationToken ct)
    {
        if (!CanSend(state, options.Role) || state.Credentials is not { } link
            || !options.IsEnabled || version == 1 && options.Role == "configs")
        {
            return [];
        }

        var rows = await grants.ReadAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
        var documents = new List<FederationReplicaDocument>(rows.Length);
        foreach (var grant in rows)
        {
            var publication = await publications.ReadPublicationAsync(grant.PublicationId, ct).ConfigureAwait(false);
            if (publication is not { IsEnabled: true, Configs.Count: > 0 }
                || version == 1 && publication.Configs.Count != 1)
            {
                continue;
            }

            var document = Document(grant.TokenHash, publication, version, options.Role);
            if (FederationReplicaFormat.Links(document.Body, document.MemberIds) is null)
            {
                throw new InvalidDataException("A federated publication contains an invalid or oversized configuration.");
            }

            documents.Add(document);
        }

        if (documents.Count == 0)
        {
            return [];
        }

        var current = await grants.ReadAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
        var allowed = current.Select(item => item.TokenHash).ToHashSet(StringComparer.Ordinal);
        return [.. documents.Where(item => allowed.Contains(item.TokenHash))];
    }

    internal static FederationReplicaDocument Document(string tokenHash, SubscriptionPublication publication, int version, string role)
    {
        var feed = new ClientFeed(publication.Configs.Select(item => item.Link).ToArray(), 0, 0, 0);
        return new FederationReplicaDocument(tokenHash, feed.Body,
            version > 1 ? publication.Configs.Select(item => item.MemberId).ToArray() : null,
            role == "configs" ? role : null);
    }

    internal static bool CanSend(FederationExchangeState state, string role) =>
        (JsonSerializer.Deserialize<FederationRole[]>(state.Peer.RolesJson, FederationProtocol.Json) ?? [])
        .Any(item => item.Role == role && item.Direction is "send" or "both");
}
