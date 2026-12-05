using System.Buffers.Text;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationReplicaDocument(string TokenHash, string Body);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationReplicaMessage(
    int ReplicaVersion, Guid SenderId, Guid RecipientId, string LinkId, long Revision,
    DateTimeOffset SentAt, string Nonce, string? ReplyTo, FederationReplicaDocument[] Replicas);

internal sealed class FederationReplicaSync(
    FederationStore store, FederationTransport transport, FederationSignatures signatures, FederationReplicaFeeds feeds,
    FederationReplicaProtection protection, TimeProvider time, ILogger<FederationReplicaSync> logger)
{
    internal static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(24);
    internal const int MaxBodyBytes = 2 * 1024 * 1024;
    internal const int MaxDocumentBytes = 128 * 1024;
    private const int MaxPayloadBytes = (MaxBodyBytes - 512) / 4 * 3;

    internal async Task RefreshAsync(FederationExchangeState state, CancellationToken ct)
    {
        if (state.Credentials is not { } link || Direction(state) is not { } direction
            || FederationProtocol.Address(state.Peer.HttpsAddress) is not { } address)
        {
            return;
        }

        var started = time.GetUtcNow();
        var nonce = FederationSignatures.NewNonce();
        var request = await PrepareAsync(state, link, direction, nonce, null, ct).ConfigureAwait(false);
        if (request is null)
        {
            return;
        }

        var reply = await transport.CallAsync<FederationSignedMessage>(address, "replicate", null, request, ct, MaxBodyBytes)
            .ConfigureAwait(false);
        if (reply?.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            await ClearAsync(state.Peer.Id, link.LinkId, started, ct).ConfigureAwait(false);
            return;
        }

        if (reply?.Status != HttpStatusCode.OK)
        {
            return;
        }

        var localId = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        var message = Verify(reply.Data, state, link, direction, localId, nonce, time.GetUtcNow());
        if (message is not null)
        {
            await SaveAsync(state, link, message, ct).ConfigureAwait(false);
        }
    }

    internal async Task<FederationSyncReply> AcceptAsync(FederationSignedMessage request, CancellationToken ct)
    {
        if (request.SenderId == Guid.Empty
            || await store.FindExchangeAsync(request.SenderId, ct).ConfigureAwait(false) is not { Credentials: { } link } state
            || Direction(state) is not { } direction
            || Verify(request, state, link, direction, await store.GetIdentityAsync(ct).ConfigureAwait(false),
                null, time.GetUtcNow()) is not { } message)
        {
            return new FederationSyncReply(StatusCodes.Status403Forbidden);
        }

        if (!await SaveAsync(state, link, message, ct).ConfigureAwait(false))
        {
            return new FederationSyncReply(StatusCodes.Status409Conflict);
        }

        var reply = await PrepareAsync(state, link, direction, FederationSignatures.NewNonce(), message.Nonce, ct)
            .ConfigureAwait(false);
        return reply is null
            ? new FederationSyncReply(StatusCodes.Status503ServiceUnavailable)
            : new FederationSyncReply(StatusCodes.Status200OK, reply);
    }

    internal async Task PruneAsync(CancellationToken ct) =>
        await store.PruneReplicasAsync(time.GetUtcNow() - CacheLifetime, ct).ConfigureAwait(false);

    internal async Task ClearAsync(Guid peerId, string linkId, DateTimeOffset attempt, CancellationToken ct) =>
        await store.ClearReplicasAsync(peerId, linkId, attempt, ct).ConfigureAwait(false);

    private async Task<FederationSignedMessage?> PrepareAsync(FederationExchangeState state, FederationCredentials link,
        string direction, string nonce, string? replyTo, CancellationToken ct)
    {
        var revision = await store.ReserveReplicaRevisionAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
        if (revision == 0)
        {
            return null;
        }

        var documents = await BuildAsync(state, direction, ct).ConfigureAwait(false);
        if (documents is null)
        {
            return null;
        }

        if (documents.Length > 0)
        {
            var current = await store.GetReplicaGrantsAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
            var allowed = current.Select(item => Base64Url.EncodeToString(item.TokenHash)).ToHashSet(StringComparer.Ordinal);
            documents = [.. documents.Where(item => allowed.Contains(item.TokenHash))];
        }

        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var currentLink = await store.FindExchangeAsync(state.Peer.Id, ct).ConfigureAwait(false);
        if (currentLink?.Credentials?.LinkId != link.LinkId)
        {
            return null;
        }

        var message = new FederationReplicaMessage(1, identity.ServerId, state.Peer.Id, link.LinkId, revision,
            time.GetUtcNow(), nonce, replyTo, documents);
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, FederationProtocol.Json);
        if (!ValidDocuments(documents) || payload.Length > MaxPayloadBytes)
        {
            logger.LogWarning("Federation replica snapshot exceeds the exchange limit or is invalid for {ServerId}", state.Peer.Id);
            return null;
        }

        return FederationSignatures.SignBytes(identity, payload);
    }

    private async Task<FederationReplicaDocument[]?> BuildAsync(
        FederationExchangeState state, string direction, CancellationToken ct)
    {
        try
        {
            return direction is "send" or "both"
                ? await feeds.BuildAsync(state, ct).ConfigureAwait(false)
                : [];
        }
        catch (InvalidDataException ex)
        {
            logger.LogWarning(ex, "Could not prepare federation replica snapshot for {ServerId}", state.Peer.Id);
            return null;
        }
    }

    internal FederationReplicaMessage? Verify(FederationSignedMessage? signed, FederationExchangeState state,
        FederationCredentials link, string direction, Guid localId, string? replyTo, DateTimeOffset now)
    {
        var message = signatures.VerifyDocument<FederationReplicaMessage>(signed, state, MaxPayloadBytes);
        return message is { ReplicaVersion: 1, Revision: > 0 } && message.SenderId == state.Peer.Id
            && message.RecipientId == localId && message.LinkId == link.LinkId && message.ReplyTo == replyTo
            && FederationSignatures.Fresh(message.SentAt, now) && FederationSignatures.ValidNonce(message.Nonce)
            && (direction is "receive" or "both" || message.Replicas is { Length: 0 })
            && ValidDocuments(message.Replicas) ? message : null;
    }

    private async Task<bool> SaveAsync(FederationExchangeState state, FederationCredentials link,
        FederationReplicaMessage message, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var replicas = message.Replicas.Select(item => new FederationReplica(
            Base64Url.DecodeFromChars(item.TokenHash), protection.Protect(item.TokenHash, item.Body))).ToArray();
        return await store.ReceiveReplicasAsync(state.Peer.Id, link.LinkId, message.Revision,
            now, replicas, ct).ConfigureAwait(false);
    }

    internal static string? Direction(FederationExchangeState state) =>
        (JsonSerializer.Deserialize<FederationRole[]>(state.Peer.RolesJson, FederationProtocol.Json) ?? [])
            .FirstOrDefault(role => role.Role == "subscriptions")?.Direction;

    internal static bool ValidDocuments(FederationReplicaDocument[]? documents) =>
        documents is { Length: <= FederationStore.MaxReplicaGrants }
        && documents.All(item => item is not null && ValidHash(item.TokenHash)
            && item.Body is { Length: > 0 and <= MaxDocumentBytes } && FederationReplicaFeeds.ValidBody(item.Body))
        && documents.Select(item => item.TokenHash).Distinct(StringComparer.Ordinal).Count() == documents.Length;

    private static bool ValidHash(string input) =>
        FederationProtocol.ValidToken(input) && Base64Url.IsValid(input)
        && Base64Url.EncodeToString(Base64Url.DecodeFromChars(input)) == input;
}

internal static class FederationReplicaEndpoints
{
    internal static void MapFederationReplicas(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/api/federation/exchange/replicate", AcceptAsync)
            .WithMetadata(new RequestSizeLimitAttribute(FederationReplicaSync.MaxBodyBytes));

    private static async Task<IResult> AcceptAsync(
        FederationSignedMessage request, HttpContext http, FederationReplicaSync sync, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var reply = await sync.AcceptAsync(request, ct).ConfigureAwait(false);
        return reply.Data is { } data ? Results.Ok(data) : Results.StatusCode(reply.Status);
    }
}
