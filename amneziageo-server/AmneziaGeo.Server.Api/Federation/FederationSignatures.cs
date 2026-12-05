using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationSignedMessage(Guid SenderId, string Payload, string Signature);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationMessage(
    int Version, Guid SenderId, Guid RecipientId, string LinkId, long Revision,
    DateTimeOffset SentAt, string Nonce, string? ReplyTo, FederationCatalog[] Catalogs);

internal sealed class FederationSignatures(ILogger<FederationSignatures> logger)
{
    internal static readonly TimeSpan MessageLifetime = TimeSpan.FromMinutes(3);

    private const int MaxPayloadBytes = 45 * 1024;
    private const string Curve = "1.2.840.10045.3.1.7";

    internal static string LinkId(string invitationToken) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes("ageo-federation-link-v1:" + invitationToken)));

    internal static string PublicKey(FederationSigningIdentity identity)
    {
        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(identity.SigningKey, out _);
        return Base64Url.EncodeToString(signer.ExportSubjectPublicKeyInfo());
    }

    internal byte[]? ReadPublicKey(string value)
    {
        if (value is not { Length: > 0 and <= 128 } || !UrlCharacters(value))
        {
            return null;
        }

        try
        {
            var key = Base64Url.DecodeFromChars(value);
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(key, out var read);
            return read == key.Length && verifier.ExportParameters(false).Curve.Oid.Value == Curve ? key : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            logger.LogDebug(ex, "Invalid federation public key");
            return null;
        }
    }

    internal static FederationSignedMessage Sign(
        FederationSigningIdentity identity, Guid recipientId, string linkId, long revision,
        DateTimeOffset now, FederationCatalog[] catalogs, string? replyTo = null, string? nonce = null)
    {
        var message = new FederationMessage(1, identity.ServerId, recipientId, linkId, revision, now,
            nonce ?? NewNonce(), replyTo, catalogs);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, FederationProtocol.Json);
        using var signer = ECDsa.Create();
        signer.ImportPkcs8PrivateKey(identity.SigningKey, out _);
        var signature = signer.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return new FederationSignedMessage(identity.ServerId, Base64Url.EncodeToString(bytes), Base64Url.EncodeToString(signature));
    }

    internal FederationMessage? Verify(
        FederationSignedMessage? signed, FederationExchangeState peer, Guid recipientId, DateTimeOffset now)
    {
        if (peer.Credentials is not { } link || signed is null || signed.SenderId != peer.Peer.Id
            || signed.Payload is not { Length: > 0 and <= MaxPayloadBytes / 3 * 4 }
            || signed.Signature is not { Length: 86 } || !UrlCharacters(signed.Payload) || !UrlCharacters(signed.Signature))
        {
            return null;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(signed.Payload);
            var signature = Base64Url.DecodeFromChars(signed.Signature);
            using var verifier = ECDsa.Create();
            verifier.ImportSubjectPublicKeyInfo(link.PeerKey, out var read);
            if (read != link.PeerKey.Length || !verifier.VerifyData(bytes, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return null;
            }

            var message = JsonSerializer.Deserialize<FederationMessage>(bytes, FederationProtocol.Json);
            return message is { Version: 1, Revision: > 0 } && message.SenderId == signed.SenderId
                && message.RecipientId == recipientId && message.LinkId == link.LinkId
                && message.SentAt >= now - MessageLifetime && message.SentAt <= now + MessageLifetime
                && ValidNonce(message.Nonce) && (message.ReplyTo is null || ValidNonce(message.ReplyTo))
                && FederationCatalogs.Valid(message.Catalogs) ? message : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            logger.LogDebug(ex, "Invalid federation message");
            return null;
        }
    }

    internal static string NewNonce() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));

    private static bool ValidNonce(string? value) => value is { Length: 22 } && UrlCharacters(value);

    private static bool UrlCharacters(string value) =>
        value.All(one => char.IsAsciiLetterOrDigit(one) || one is '_' or '-');
}
