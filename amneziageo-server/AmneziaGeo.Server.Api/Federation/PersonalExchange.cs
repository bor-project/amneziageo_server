using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Federation;

internal interface IPersonalExchange
{
    Task<DelegationReply?> SendAsync(
        Guid serverId,
        DelegationRequest request,
        CancellationToken ct);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PersonalExchangeRequest(
    string Purpose,
    Guid SenderId,
    Guid RecipientId,
    string LinkId,
    DateTimeOffset SentAt,
    string Nonce,
    string PublicKey,
    DelegationRequest Request);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PersonalExchangeAnswer(
    string Purpose,
    Guid SenderId,
    Guid RecipientId,
    string LinkId,
    DateTimeOffset SentAt,
    string ReplyTo,
    string PublicKey,
    SealedAnswer Response);

internal sealed class PersonalExchange : IPersonalExchange
{
    internal const string RequestPurpose = "personal-assignment-v1";
    internal const string AnswerPurpose = "personal-assignment-reply-v1";
    private readonly FederationStore _store;
    private readonly IFederationTransport _transport;
    private readonly FederationSignatures _signatures;
    private readonly TimeProvider _time;
    private readonly ILogger<PersonalExchange> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalExchange(
        FederationStore store,
        IFederationTransport transport,
        FederationSignatures signatures,
        TimeProvider time,
        ILogger<PersonalExchange> logger)
    {
        _store = store;
        _transport = transport;
        _signatures = signatures;
        _time = time;
        _logger = logger;
    }

    public async Task<DelegationReply?> SendAsync(
        Guid serverId,
        DelegationRequest request,
        CancellationToken ct)
    {
        var peer = await _store.FindExchangeAsync(serverId, ct).ConfigureAwait(false);
        if (!Active(peer) || peer?.Credentials is not { } link
            || FederationProtocol.Address(peer.Peer.HttpsAddress) is not { } address)
        {
            return null;
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        if (identity.ServerId == serverId)
        {
            return null;
        }

        var key = Curve25519.Create();
        var now = _time.GetUtcNow();
        var nonce = PeerToken.Nonce();
        var question = new PersonalExchangeRequest(
            RequestPurpose,
            identity.ServerId,
            serverId,
            link.LinkId,
            now,
            nonce,
            key.PublicKey,
            request);
        var signed = FederationSignatures.SignDocument(identity, question);
        var reply = await _transport.CallAsync<FederationSignedMessage>(
            address, "personal", null, signed, ct, FederationReplicaSync.MaxBodyBytes).ConfigureAwait(false);
        if (reply is not { Status: HttpStatusCode.OK, Data: { } message })
        {
            return null;
        }

        var response = _signatures.VerifyDocument<PersonalExchangeAnswer>(message, peer, FederationReplicaSync.MaxBodyBytes);
        var received = _time.GetUtcNow();
        if (response is not { Purpose: AnswerPurpose } || response.ReplyTo != signed.Signature
            || response.SenderId != serverId || response.RecipientId != identity.ServerId
            || response.LinkId != link.LinkId || !FederationSignatures.Fresh(response.SentAt, received)
            || !FederationSignatures.Fresh(now, received) || !Curve25519.IsKey(response.PublicKey)
            || !await CurrentAsync(_store, peer, ct).ConfigureAwait(false))
        {
            return null;
        }

        return Open(key, nonce, response);
    }

    internal static bool Active(FederationExchangeState? state) =>
        state is { Link.Enabled: true, Credentials: { } link, Error: not "unauthorized" }
        && FederationProtocol.ValidToken(link.LinkId);

    internal static async Task<bool> CurrentAsync(
        FederationStore store,
        FederationExchangeState peer,
        CancellationToken ct)
    {
        var current = await store.FindExchangeAsync(peer.Peer.Id, ct).ConfigureAwait(false);
        return Active(current) && current?.Credentials is { } link && peer.Credentials is { } accepted
            && link.LinkId == accepted.LinkId && current.Policy.Revision == peer.Policy.Revision
            && current.Peer.PairedUtc == peer.Peer.PairedUtc && link.PeerKey.SequenceEqual(accepted.PeerKey);
    }

    private DelegationReply? Open(KeyPair key, string nonce, PersonalExchangeAnswer response)
    {
        var shared = PeerToken.Shared(key.PrivateKey, response.PublicKey);
        try
        {
            var empty = new byte[Curve25519.KeySize];
            if (CryptographicOperations.FixedTimeEquals(shared, empty)
                || PeerToken.Open(shared, nonce, response.Response, AnswerPurpose) is not { } bytes)
            {
                return null;
            }

            try
            {
                return JsonSerializer.Deserialize<DelegationReply>(bytes, FederationProtocol.Json);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "Invalid personal assignment reply");
                return null;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }
}
