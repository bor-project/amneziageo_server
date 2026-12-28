using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

internal static class PersonalExchangeEndpoint
{
    private static readonly Lock Gate = new();
    private static readonly HashSet<(Guid Sender, string Nonce)> Seen = [];
    private static readonly PriorityQueue<(Guid Sender, string Nonce), DateTimeOffset> Expirations = new();

    internal static void MapPersonalExchange(this IEndpointRouteBuilder routes)
    {
        var limit = new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes);
        routes.MapPost("/api/federation/exchange/personal", AcceptAsync).WithMetadata(limit);
    }

    internal static async Task<IResult> AcceptAsync(
        HttpContext http,
        FederationSignedMessage request,
        [FromServices] FederationStore store,
        [FromServices] FederationSignatures signatures,
        [FromServices] TimeProvider time,
        [FromServices] IPersonalReceiver receiver,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps || request.SenderId == Guid.Empty)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var peer = await store.FindExchangeAsync(request.SenderId, ct).ConfigureAwait(false);
        if (!PersonalExchange.Active(peer) || peer?.Credentials is not { } link
            || FederationProtocol.Address(peer.Peer.HttpsAddress) is null)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var question = signatures.VerifyDocument<PersonalExchangeRequest>(request, peer, FederationProtocol.MaxBodyBytes);
        var now = time.GetUtcNow();
        if (question is not { Purpose: PersonalExchange.RequestPurpose }
            || question.SenderId != peer.Peer.Id || question.LinkId != link.LinkId
            || question.RecipientId == question.SenderId || !FederationSignatures.Fresh(question.SentAt, now)
            || !PeerToken.IsNonce(question.Nonce) || question.Nonce.Length != 24
            || !Curve25519.IsKey(question.PublicKey))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        if (identity.ServerId != question.RecipientId || !Reserve(question, now))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var key = Curve25519.Create();
        var shared = PeerToken.Shared(key.PrivateKey, question.PublicKey);
        try
        {
            var empty = new byte[Curve25519.KeySize];
            if (CryptographicOperations.FixedTimeEquals(shared, empty))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var reply = await receiver.ReceiveAsync(peer.Peer.Id, link.LinkId, question.Request, ct).ConfigureAwait(false);
            if (reply is null || !await PersonalExchange.CurrentAsync(store, peer, ct).ConfigureAwait(false))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var sentAt = time.GetUtcNow();
            var response = Seal(shared, question.Nonce, reply);
            var answer = new PersonalExchangeAnswer(
                PersonalExchange.AnswerPurpose,
                identity.ServerId,
                peer.Peer.Id,
                link.LinkId,
                sentAt,
                request.Signature,
                key.PublicKey,
                response);
            var signed = FederationSignatures.SignDocument(identity, answer);
            return Results.Ok(signed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private static SealedAnswer Seal(byte[] shared, string nonce, DelegationReply reply)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, FederationProtocol.Json);
        try
        {
            return PeerToken.Seal(shared, nonce, bytes, PersonalExchange.AnswerPurpose);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static bool Reserve(PersonalExchangeRequest question, DateTimeOffset now)
    {
        lock (Gate)
        {
            while (Expirations.TryPeek(out var expired, out var deadline) && deadline < now)
            {
                Expirations.Dequeue();
                Seen.Remove(expired);
            }

            var key = (question.SenderId, question.Nonce);
            if (Seen.Count >= 65536 || !Seen.Add(key))
            {
                return false;
            }

            var expires = question.SentAt + FederationSignatures.MessageLifetime;
            Expirations.Enqueue(key, expires);
            return true;
        }
    }
}
