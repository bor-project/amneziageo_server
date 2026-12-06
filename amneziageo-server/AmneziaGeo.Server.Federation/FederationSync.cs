using System.Net;
using System.Text.Json;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record FederationExchangeAnswer(
    bool Enabled, DateTimeOffset? LastAttemptAt, DateTimeOffset? LastSuccessAt, string? Error, FederationCatalog[] Catalogs);

internal sealed record FederationSyncReply(int Status, FederationSignedMessage? Data = null);

internal sealed class FederationSync(
    FederationStore store, FederationTransport transport, FederationSignatures signatures, IFederationCatalogSource catalogs,
    TimeProvider time, ILogger<FederationSync> logger, FederationReplicaSync? replicas = null)
{
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(24);

    internal FederationPeerAnswer Answer(FederationExchangeState state)
    {
        var roles = Roles(state);
        var received = state.Credentials is not null && state.Error != "unauthorized"
            && state.ReceivedJson is { } json && state.LastSuccessAt >= time.GetUtcNow() - CacheLifetime
                ? ReadCatalogs(json) : [];
        return new FederationPeerAnswer(state.Peer.Id, state.Peer.HttpsAddress, state.Peer.PairedUtc, roles,
            new FederationExchangeAnswer(state.Credentials is not null, state.LastAttemptAt, state.LastSuccessAt, state.Error,
                MatchesRoles(received, Incoming(roles)) ? received : []));
    }

    internal async Task<FederationExchangeState?> RefreshAsync(FederationExchangeState state, CancellationToken ct)
    {
        if (state.Credentials is not { } link)
        {
            return state;
        }

        var started = time.GetUtcNow();
        var error = await ExchangeAsync(state, link, ct).ConfigureAwait(false);
        await store.RecordExchangeAttemptAsync(state.Peer.Id, link.LinkId, started, error, ct).ConfigureAwait(false);
        if (replicas is not null)
        {
            if (error == "unauthorized")
            {
                await replicas.ClearAsync(state.Peer.Id, link.LinkId, started, ct).ConfigureAwait(false);
            }
            else
            {
                await replicas.RefreshAsync(state, ct).ConfigureAwait(false);
            }
        }

        return await store.FindExchangeAsync(state.Peer.Id, ct).ConfigureAwait(false);
    }

    internal async Task<FederationSyncReply> AcceptAsync(FederationSignedMessage request, CancellationToken ct)
    {
        if (request.SenderId == Guid.Empty
            || await store.FindExchangeAsync(request.SenderId, ct).ConfigureAwait(false) is not { Credentials: { } link } state)
        {
            return new FederationSyncReply(StatusCodes.Status403Forbidden);
        }

        var localId = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var message = signatures.Verify(request, state, localId, now);
        var roles = Roles(state);
        if (message is not { ReplyTo: null } || !MatchesRoles(message.Catalogs, Incoming(roles)))
        {
            return new FederationSyncReply(StatusCodes.Status403Forbidden);
        }

        if (!await SaveAsync(state, link, message, now, ct).ConfigureAwait(false))
        {
            return new FederationSyncReply(StatusCodes.Status409Conflict);
        }

        var sent = await catalogs.ReadAsync(Outgoing(roles), ct).ConfigureAwait(false);
        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var revision = await store.ReserveExchangeRevisionAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
        if (revision == 0)
        {
            return new FederationSyncReply(StatusCodes.Status403Forbidden);
        }

        return new FederationSyncReply(StatusCodes.Status200OK,
            FederationSignatures.Sign(identity, state.Peer.Id, link.LinkId, revision, time.GetUtcNow(), sent, replyTo: message.Nonce));
    }

    private async Task<string?> ExchangeAsync(FederationExchangeState state, FederationCredentials link, CancellationToken ct)
    {
        if (FederationProtocol.Address(state.Peer.HttpsAddress) is not { } address)
        {
            return "invalid";
        }

        var roles = Roles(state);
        var sent = await catalogs.ReadAsync(Outgoing(roles), ct).ConfigureAwait(false);
        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var revision = await store.ReserveExchangeRevisionAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
        if (revision == 0)
        {
            return "unauthorized";
        }

        var nonce = FederationSignatures.NewNonce();
        var request = FederationSignatures.Sign(identity, state.Peer.Id, link.LinkId, revision, time.GetUtcNow(), sent, nonce: nonce);
        var response = await transport.CallAsync<FederationSignedMessage>(address, "sync", null, request, ct,
            FederationProtocol.MaxSyncBytes).ConfigureAwait(false);
        if (response?.Status != HttpStatusCode.OK)
        {
            return response?.Status switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "unauthorized",
                HttpStatusCode.Conflict or HttpStatusCode.BadRequest => "invalid",
                HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable => "unavailable",
                _ => "unreachable",
            };
        }

        var now = time.GetUtcNow();
        var received = signatures.Verify(response.Data, state, identity.ServerId, now);
        if (received is null || received.ReplyTo != nonce || !MatchesRoles(received.Catalogs, Incoming(roles)))
        {
            return "invalid";
        }

        await SaveAsync(state, link, received, now, ct).ConfigureAwait(false);
        return null;
    }

    private FederationCatalog[] ReadCatalogs(string json)
    {
        try
        {
            var stored = JsonSerializer.Deserialize<FederationCatalog[]>(json, FederationProtocol.Json);
            return FederationCatalogContract.Valid(stored) ? stored! : [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid stored federation catalog");
            return [];
        }
    }

    private Task<bool> SaveAsync(FederationExchangeState state, FederationCredentials link, FederationMessage message,
        DateTimeOffset now, CancellationToken ct) =>
        store.ReceiveExchangeAsync(state.Peer.Id, link.LinkId, message.Revision,
            JsonSerializer.Serialize(message.Catalogs, FederationProtocol.Json), now, ct);

    private static FederationRole[] Roles(FederationExchangeState state) =>
        JsonSerializer.Deserialize<FederationRole[]>(state.Peer.RolesJson, FederationProtocol.Json) ?? [];

    private static IEnumerable<string> Outgoing(FederationRole[] roles) =>
        roles.Where(role => role.Direction is "send" or "both").Select(role => role.Role);

    private static IEnumerable<string> Incoming(FederationRole[] roles) =>
        roles.Where(role => role.Direction is "receive" or "both").Select(role => role.Role);

    internal static bool MatchesRoles(FederationCatalog[] sent, IEnumerable<string> expected) =>
        sent.Select(item => item.Role).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal));
}
