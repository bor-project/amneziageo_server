using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Federation;

internal interface IFederationUdpTargets
{
    Task<ProxyDestination[]?> OfferAsync(long[] interfaceIds, CancellationToken ct);

    Task<string?> CheckAsync(long proxyId, ProxyDestination[] targets, CancellationToken ct);

    Task<string?> GrantAsync(
        long proxyId,
        Guid peerId,
        string linkId,
        ProxyDestination[] targets,
        CancellationToken ct);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationUdpEnvelope(string PublicKey, FederationSignedMessage Document);

internal sealed partial class FederationPairing
{
    internal const int MaxUdpBodyBytes = 32 * 1024;
    private const int MaxUdpDocumentBytes = 20 * 1024;
    private const int UdpInvitationVersion = 2;
    private const string UdpScopeKind = "udp-targets-v1";
    private const string UdpOfferPurpose = "udp-targets-offer-v1";
    private const string UdpAcceptPurpose = "udp-targets-accept-v1";
    private const string UdpReceiptPurpose = "udp-targets-receipt-v1";
    private const string EmptyRoles = "[]";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record UdpScope(string Kind, string Address, ProxyDestination[] Targets);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record UdpOffer(string Purpose, Guid IssuerId, string IssuerAddress, string InvitationId,
        DateTimeOffset SentAt, DateTimeOffset ExpiresAt, ProxyDestination[] Targets);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record UdpProof(string Purpose, Guid IssuerId, Guid RecipientId, string IssuerAddress,
        string RecipientAddress, string InvitationId, string LinkId, DateTimeOffset SentAt, string Nonce,
        ProxyDestination[] Targets);

    private sealed record VerifiedUdpOffer(UdpOffer Offer, byte[] PeerKey);

    private async Task<FederationAction<FederationInvitationAnswer>> InviteUdpAsync(
        FederationInvitationRequest request,
        CancellationToken ct)
    {
        if (_udpTargets is null)
        {
            return UdpUnavailable<FederationInvitationAnswer>();
        }

        if (request.Roles is not { Length: 0 }
            || FederationProtocol.Address(request.Address) is not { } address
            || request.UdpInterfaceIds is not { Length: > 0 and <= ProxyTargetRules.Maximum } ids
            || ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Length)
        {
            return UdpInvalidTargets<FederationInvitationAnswer>();
        }

        var offered = await _udpTargets.OfferAsync(ids, ct).ConfigureAwait(false);
        var targets = NormalizeUdpTargets(offered);
        if (targets is null)
        {
            return UdpInvalidTargets<FederationInvitationAnswer>();
        }

        var issuerId = await _store.GetIdentityAsync(ct).ConfigureAwait(false);
        var expiresAt = _time.GetUtcNow().AddMinutes(15);
        var scope = new UdpScope(UdpScopeKind, address.AbsoluteUri, targets);
        var scopeJson = JsonSerializer.Serialize(scope, FederationProtocol.Json);
        var token = await _store.CreateInvitationAsync(scopeJson, expiresAt, ct).ConfigureAwait(false);
        var link = new FederationInvitationLink(UdpInvitationVersion, issuerId, address.AbsoluteUri, token);
        var invitation = FederationProtocol.Encode(link);
        var answer = new FederationInvitationAnswer(invitation, expiresAt);
        return FederationAction<FederationInvitationAnswer>.Ok(answer);
    }

    private async Task<FederationAction<FederationInspectAnswer>> InspectUdpAsync(
        FederationInvitationLink link,
        Uri address,
        CancellationToken ct)
    {
        var existing = await _store.FindExchangeAsync(link.ServerId, ct).ConfigureAwait(false);
        var result = await ReadUdpOfferAsync(link, address, existing, ct).ConfigureAwait(false);
        if (result.Data is not { Offer: var offer })
        {
            return new FederationAction<FederationInspectAnswer>(result.Status, Fault: result.Fault);
        }

        var roles = Array.Empty<FederationRole>();
        var inspected = new FederationInspectAnswer(address.AbsoluteUri, offer.IssuerId, offer.ExpiresAt, roles)
        {
            UdpTargets = offer.Targets,
        };
        return FederationAction<FederationInspectAnswer>.Ok(inspected);
    }

    private async Task<FederationAction<FederationPeerAnswer>> PairUdpAsync(
        FederationPairRequest request,
        FederationInvitationLink link,
        CancellationToken ct)
    {
        if (_udpTargets is null)
        {
            return UdpUnavailable<FederationPeerAnswer>();
        }

        if (request.Roles is not { Length: 0 } || request.UdpProxyId is not { } proxyId
            || proxyId is 0 or long.MinValue || FederationProtocol.Address(request.Address) is not { } ownAddress)
        {
            return UdpInvalidTargets<FederationPeerAnswer>();
        }

        using var hold = _operations.TryHold(link.ServerId);
        if (hold is null)
        {
            return Busy<FederationPeerAnswer>();
        }

        var address = new Uri(link.Address);
        var existing = await _store.FindExchangeAsync(link.ServerId, ct).ConfigureAwait(false);
        var result = await ReadUdpOfferAsync(link, address, existing, ct).ConfigureAwait(false);
        if (result.Data is not { Offer: var offer, PeerKey: var key })
        {
            return new FederationAction<FederationPeerAnswer>(result.Status, Fault: result.Fault);
        }

        var fault = await _udpTargets.CheckAsync(proxyId, offer.Targets, ct).ConfigureAwait(false);
        if (fault is not null)
        {
            return UdpRefused<FederationPeerAnswer>(fault);
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var linkId = existing?.Credentials?.LinkId ?? offer.InvitationId;
        var now = _time.GetUtcNow();
        var nonce = FederationSignatures.NewNonce();
        var proof = new UdpProof(UdpAcceptPurpose, offer.IssuerId, identity.ServerId, offer.IssuerAddress,
            ownAddress.AbsoluteUri, offer.InvitationId, linkId, now, nonce, offer.Targets);
        var publicKey = FederationSignatures.PublicKey(identity);
        var signed = FederationSignatures.SignDocument(identity, proof);
        var requestEnvelope = new FederationUdpEnvelope(publicKey, signed);
        var reply = await _transport.CallAsync<FederationSignedMessage>(
            address, "udp-accept", link.Token, requestEnvelope, ct, MaxUdpBodyBytes).ConfigureAwait(false);
        if (reply?.Data is not { } receipt)
        {
            return RemoteFailure<FederationPeerAnswer>(reply?.Status);
        }

        var acceptedAt = _time.GetUtcNow();
        var receiptProof = _signatures.VerifyDocument<UdpProof>(receipt, key, MaxUdpDocumentBytes);
        if (receipt.SenderId != link.ServerId || receiptProof is null || !MatchesReceipt(proof, receiptProof, acceptedAt))
        {
            return InvalidInvitation<FederationPeerAnswer>();
        }

        if (existing is null)
        {
            var credentials = new FederationCredentials(linkId, key);
            if (!await _store.AddPeerAsync(link.ServerId, address.AbsoluteUri, EmptyRoles, acceptedAt, ct, credentials)
                .ConfigureAwait(false))
            {
                return AlreadyPaired<FederationPeerAnswer>();
            }
        }

        fault = await _udpTargets.GrantAsync(proxyId, link.ServerId, linkId, offer.Targets, ct).ConfigureAwait(false);
        if (fault is not null)
        {
            return UdpRefused<FederationPeerAnswer>(fault);
        }

        var peer = await _store.FindExchangeAsync(link.ServerId, ct).ConfigureAwait(false);
        if (peer is null)
        {
            return AlreadyPaired<FederationPeerAnswer>();
        }

        var answer = _sync.Answer(peer);
        return FederationAction<FederationPeerAnswer>.Ok(answer);
    }

    internal async Task<FederationAction<FederationUdpEnvelope>> OfferUdpAsync(string? token, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var scope = await ReadUdpScopeAsync(token, now, ct).ConfigureAwait(false);
        if (token is null || scope is not { } saved)
        {
            return InvalidInvitation<FederationUdpEnvelope>(403);
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var invitationId = FederationSignatures.LinkId(token);
        var offer = new UdpOffer(UdpOfferPurpose, identity.ServerId, saved.Scope.Address, invitationId,
            now, saved.ExpiresAt, saved.Scope.Targets);
        var publicKey = FederationSignatures.PublicKey(identity);
        var signed = FederationSignatures.SignDocument(identity, offer);
        var envelope = new FederationUdpEnvelope(publicKey, signed);
        return FederationAction<FederationUdpEnvelope>.Ok(envelope);
    }

    internal async Task<FederationAction<FederationSignedMessage>> AcceptUdpAsync(
        FederationUdpEnvelope envelope,
        string? token,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var scope = await ReadUdpScopeAsync(token, now, ct).ConfigureAwait(false);
        if (token is null || scope is not { } saved || envelope.Document is not { SenderId: var sender } || sender == Guid.Empty)
        {
            return InvalidInvitation<FederationSignedMessage>(403);
        }

        using var hold = _operations.TryHold(sender);
        if (hold is null)
        {
            return Busy<FederationSignedMessage>();
        }

        var existing = await _store.FindExchangeAsync(sender, ct).ConfigureAwait(false);
        var key = existing?.Credentials?.PeerKey;
        if (existing is null)
        {
            key = _signatures.ReadPublicKey(envelope.PublicKey);
        }

        if (key is null)
        {
            return InvalidInvitation<FederationSignedMessage>(403);
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var proof = _signatures.VerifyDocument<UdpProof>(envelope.Document, key, MaxUdpDocumentBytes);
        var invitationId = FederationSignatures.LinkId(token);
        var linkId = existing?.Credentials?.LinkId ?? invitationId;
        if (identity.ServerId == sender || proof is not { Purpose: UdpAcceptPurpose } || proof.RecipientId != sender
            || proof.IssuerId != identity.ServerId || proof.InvitationId != invitationId || proof.LinkId != linkId
            || proof.IssuerAddress != saved.Scope.Address || !FederationSignatures.Fresh(proof.SentAt, now)
            || !FederationSignatures.ValidNonce(proof.Nonce) || proof.Targets is null
            || !proof.Targets.SequenceEqual(saved.Scope.Targets)
            || FederationProtocol.Address(proof.RecipientAddress) is not { } recipientAddress
            || recipientAddress.AbsoluteUri != proof.RecipientAddress
            || existing is not null && existing.Peer.HttpsAddress != proof.RecipientAddress)
        {
            return InvalidInvitation<FederationSignedMessage>(403);
        }

        var credentials = new FederationCredentials(linkId, key);
        var savedAt = _time.GetUtcNow();
        var accepted = linkId == invitationId
            ? await _store.AcceptInvitationAsync(
                token, sender, proof.RecipientAddress, EmptyRoles, savedAt, ct, credentials, activeOnly: true)
                .ConfigureAwait(false)
            : await _store.AcceptSupplementalInvitationAsync(token, sender, proof.RecipientAddress, credentials, savedAt, ct)
                .ConfigureAwait(false);
        if (accepted != FederationAcceptResult.Accepted)
        {
            return accepted == FederationAcceptResult.PeerExists
                ? AlreadyPaired<FederationSignedMessage>()
                : InvalidInvitation<FederationSignedMessage>(403);
        }

        var receipt = proof with { Purpose = UdpReceiptPurpose, SentAt = savedAt };
        var signed = FederationSignatures.SignDocument(identity, receipt);
        return FederationAction<FederationSignedMessage>.Ok(signed);
    }

    private async Task<FederationAction<VerifiedUdpOffer>> ReadUdpOfferAsync(
        FederationInvitationLink link,
        Uri address,
        FederationExchangeState? existing,
        CancellationToken ct)
    {
        if (existing is not null && (existing.Peer.HttpsAddress != address.AbsoluteUri || existing.Credentials is null))
        {
            return AlreadyPaired<VerifiedUdpOffer>();
        }

        var reply = await _transport.CallAsync<FederationUdpEnvelope>(
            address, "udp-inspect", link.Token, null, ct, MaxUdpBodyBytes).ConfigureAwait(false);
        if (reply?.Data is not { } envelope)
        {
            return RemoteFailure<VerifiedUdpOffer>(reply?.Status);
        }

        var key = existing?.Credentials?.PeerKey ?? _signatures.ReadPublicKey(envelope.PublicKey);
        if (key is null || envelope.Document is not { } document || document.SenderId != link.ServerId)
        {
            return InvalidInvitation<VerifiedUdpOffer>();
        }

        var offer = _signatures.VerifyDocument<UdpOffer>(document, key, MaxUdpDocumentBytes);
        var invitationId = FederationSignatures.LinkId(link.Token);
        var now = _time.GetUtcNow();
        if (offer is not { Purpose: UdpOfferPurpose } || offer.IssuerId != link.ServerId
            || offer.IssuerAddress != address.AbsoluteUri || offer.InvitationId != invitationId
            || offer.ExpiresAt <= now || !FederationSignatures.Fresh(offer.SentAt, now))
        {
            return InvalidInvitation<VerifiedUdpOffer>();
        }

        var targets = NormalizeUdpTargets(offer.Targets);
        if (targets is null || !targets.SequenceEqual(offer.Targets))
        {
            return InvalidInvitation<VerifiedUdpOffer>();
        }

        var verified = new VerifiedUdpOffer(offer, key);
        return FederationAction<VerifiedUdpOffer>.Ok(verified);
    }

    private async Task<(UdpScope Scope, DateTimeOffset ExpiresAt)?> ReadUdpScopeAsync(
        string? token,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (token is null || !FederationProtocol.ValidToken(token)
            || await _store.GetInvitationAsync(token, now, ct).ConfigureAwait(false) is not { } saved
            || !IsUdpScope(saved.RoleScopeJson))
        {
            return null;
        }

        var scope = JsonSerializer.Deserialize<UdpScope>(saved.RoleScopeJson, FederationProtocol.Json);
        return scope is { Kind: UdpScopeKind } ? (scope, saved.ExpiresUtc) : null;
    }

    private static bool IsUdpScope(string value) => value.StartsWith('{');

    private static ProxyDestination[]? NormalizeUdpTargets(ProxyDestination[]? targets)
    {
        if (targets is not { Length: > 0 and <= ProxyTargetRules.Maximum })
        {
            return null;
        }

        var policy = new ProxyTargets(true, targets);
        return ProxyTargetRules.TryNormalize(policy, out var normalized) && normalized is not null
            ? [.. normalized.Destinations] : null;
    }

    private static bool MatchesReceipt(UdpProof sent, UdpProof received, DateTimeOffset now) =>
        received.Purpose == UdpReceiptPurpose && received.IssuerId == sent.IssuerId && received.RecipientId == sent.RecipientId
        && received.IssuerAddress == sent.IssuerAddress && received.RecipientAddress == sent.RecipientAddress
        && received.InvitationId == sent.InvitationId && received.LinkId == sent.LinkId && received.Nonce == sent.Nonce
        && FederationSignatures.Fresh(received.SentAt, now) && received.Targets is not null
        && received.Targets.SequenceEqual(sent.Targets);

    private static FederationAction<T> UdpInvalidTargets<T>() where T : class =>
        FederationAction<T>.Refuse(400, "federation-udp-targets", "select valid AmneziaWG interfaces or a transport proxy");

    private static FederationAction<T> UdpUnavailable<T>() where T : class =>
        FederationAction<T>.Refuse(409, "federation-udp-unavailable", "UDP destinations are not available");

    private static FederationAction<T> UdpRefused<T>(string reason) where T : class =>
        FederationAction<T>.Refuse(409, reason, "the UDP destinations could not be applied");
}
