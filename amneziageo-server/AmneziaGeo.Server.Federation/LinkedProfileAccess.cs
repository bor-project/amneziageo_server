using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfilePass(string Purpose, Guid Issuer, Guid Recipient, string Link, string Role, string Grant,
    string Subscription, long Member, long Vpn, string ClientKey, string ServerKey, long Expires, string Address);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfileStamp(string Purpose, Guid Issuer, string Subscription, long Member, long Vpn,
    long Revision, string Role, string Digest, string Binding);

internal static class LinkedProfileAccess
{
    internal const string Path = "api/federation/public/member";
    internal const string Purpose = "profile-read-v1";

    internal static string Subscription(Guid issuer, string subscription) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"subscription-v1:{issuer:D}:{subscription}")));

    internal static string Digest(FederationPublicProfile profile) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile, FederationProtocol.Json)));

    internal static FederationPublicProfile Sign(FederationSigningIdentity identity, string role, ServerConfig endpoint,
        TunnelClient client, FederationPublicProfile profile, long revision)
    {
        var stamp = Stamp(identity.ServerId, role, endpoint, client, profile, revision);
        return profile with { Proof = FederationSignatures.SignDocument(identity, stamp) };
    }

    internal static ProfileStamp Stamp(Guid issuer, string role, ServerConfig endpoint, TunnelClient client,
        FederationPublicProfile profile, long revision)
    {
        var digest = Digest(profile);
        var shared = PeerToken.Shared(endpoint.PrivateKey, client.PublicKey);
        var binding = HMACSHA256.HashData(shared, Encoding.UTF8.GetBytes("profile-keys-v1:" + ClientText.Preshared(endpoint, client)));
        CryptographicOperations.ZeroMemory(shared);
        return new ProfileStamp("profile-v1", issuer, Subscription(issuer, client.SubscriptionId),
            client.Id, endpoint.Id, revision, role, digest, Convert.ToHexStringLower(binding));
    }

    internal static bool ValidProof(FederationPublicProfile profile, string role, FederationExchangeState state,
        FederationSignatures signatures, DateTimeOffset now) =>
        VerifiedStamp(profile, role, state, signatures, now) is not null;

    internal static ProfileStamp? VerifiedStamp(FederationPublicProfile profile, string role, FederationExchangeState state,
        FederationSignatures signatures, DateTimeOffset now) =>
        signatures.VerifyDocument<ProfileStamp>(profile.Proof, state, 2048) is { Purpose: "profile-v1", Vpn: > 0 } stamp
        && stamp.Issuer == state.Peer.Id && stamp.Role == role && stamp.Member == profile.MemberId
        && stamp.Revision >= (now - FederationSync.CacheLifetime).UtcTicks
        && stamp.Revision <= (now + FederationSignatures.MessageLifetime).UtcTicks
        && FederationCatalogContract.FileDigest(stamp.Subscription) && FederationCatalogContract.FileDigest(stamp.Binding)
        && stamp.Digest == Digest(profile with { Proof = null }) ? stamp : null;

    internal static void MapLinkedProfiles(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/" + Path, ReadAsync).WithMetadata(new RequestSizeLimitAttribute(4096));
    }

    internal static async Task<IResult> ReadAsync(FederationSignedMessage request, HttpContext http, FederationStore store,
        FederationSignatures signatures, FederationReplicaProtection protection, IFederationAvailability available,
        ILoggerFactory logs, TimeProvider time, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var now = time.GetUtcNow();
        if (!http.Request.IsHttps || await store.FindExchangeAsync(request.SenderId, ct).ConfigureAwait(false) is not { } state
            || state.Error == "unauthorized"
            || signatures.VerifyDocument<ProfilePass>(request, state, 2048) is not { Purpose: Purpose } pass
            || pass.Issuer != request.SenderId || pass.Link != state.Credentials?.LinkId
            || pass.Recipient != await store.GetIdentityAsync(ct).ConfigureAwait(false)
            || pass.Expires <= now.UtcTicks || pass.Expires > (now + FederationSync.CacheLifetime + FederationSignatures.MessageLifetime).UtcTicks
            || pass.Role is not ("subscriptions" or "amnezia") || !FederationProtocol.ValidToken(pass.Grant)
            || !Base64Url.IsValid(pass.Grant) || !await available.HasAsync(pass.Role, ct).ConfigureAwait(false)
            || FederationReplicaSync.Direction(state, pass.Role) is not ("receive" or "both")
            || !state.Policy.Roles.Any(item => item.Role == pass.Role && item.ReceiveReplicas && item.ServeReplicas)
            || await store.FindReplicaAsync(Base64Url.DecodeFromChars(pass.Grant), now - FederationReplicaSync.CacheLifetime,
                ct, pass.Role, publicOnly: true, source: pass.Issuer, linkId: pass.Link).ConfigureAwait(false) is not { } replica
            || FederationReplicaDelivery.ReadCached(replica, protection, logs.CreateLogger("LinkedProfiles")) is not { } document
            || !FederationReplicaSync.ValidPublicDocument(document)
            || document.PublicProfiles!.SingleOrDefault(item => item.MemberId == pass.Member) is not { Proof: { } proof } profile
            || profile.ClientPublicKey != pass.ClientKey || profile.ServerPublicKey != pass.ServerKey
            || signatures.VerifyDocument<ProfileStamp>(proof, state, 2048) is not { Purpose: "profile-v1" } stamp
            || stamp.Issuer != pass.Issuer || stamp.Subscription != pass.Subscription || stamp.Role != pass.Role
            || stamp.Member != pass.Member || stamp.Vpn != pass.Vpn
            || stamp.Revision < (now - FederationSync.CacheLifetime).UtcTicks
            || stamp.Revision > (now + FederationSignatures.MessageLifetime).UtcTicks
            || stamp.Digest != Digest(profile with { Proof = null }))
        {
            return Results.NotFound();
        }

        return Results.Json(profile, FederationProtocol.Json);
    }
}
