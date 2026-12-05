using System.Security.Cryptography;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class FederationReplicaProtocolTests
{
    [Fact]
    public void ReplicaMessagesAreBoundToRecipientLinkRequestAndTime()
    {
        var now = new DateTimeOffset(2026, 12, 5, 20, 30, 0, TimeSpan.Zero);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var identity = new FederationSigningIdentity(Guid.NewGuid(), key.ExportPkcs8PrivateKey());
        var credentials = new FederationCredentials("test-link", key.ExportSubjectPublicKeyInfo());
        var peer = new FederationExchangeState(new FederationPeer(identity.ServerId, "https://peer.example.net/",
            """[{"role":"subscriptions","direction":"receive"}]""", now), credentials, null, null, null, null);
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var sync = new FederationReplicaSync(null!, null!, signer, null!, null!, TimeProvider.System,
            NullLogger<FederationReplicaSync>.Instance);
        var recipient = Guid.NewGuid();
        var requestNonce = FederationSignatures.NewNonce();
        var message = new FederationReplicaMessage(1, identity.ServerId, recipient, credentials.LinkId, 17,
            now, FederationSignatures.NewNonce(), requestNonce, []);
        var signed = FederationSignatures.SignDocument(identity, message);

        Assert.Equal("receive", FederationReplicaSync.Direction(peer));
        Assert.NotNull(sync.Verify(signed, peer, credentials, "receive", recipient, requestNonce, now));
        Assert.Null(sync.Verify(signed, peer, credentials, "receive", Guid.NewGuid(), requestNonce, now));
        Assert.Null(sync.Verify(signed, peer, credentials with { LinkId = "other" }, "receive", recipient, requestNonce, now));
        Assert.Null(sync.Verify(signed, peer, credentials, "receive", recipient, null, now));
        Assert.Null(sync.Verify(signed, peer, credentials, "receive", recipient, requestNonce, now.AddMinutes(4)));
        Assert.Null(sync.Verify(signed with { SenderId = Guid.NewGuid() }, peer, credentials, "receive", recipient, requestNonce, now));

        var catalog = FederationSignatures.Sign(identity, recipient, credentials.LinkId, 17, now,
            [new FederationCatalog("subscriptions", true, [])], replyTo: requestNonce);
        Assert.Null(sync.Verify(catalog, peer, credentials, "receive", recipient, requestNonce, now));
        Assert.Null(signer.Verify(signed, peer, recipient, now));
        var forged = signed with { Payload = (signed.Payload[0] == 'A' ? "B" : "A") + signed.Payload[1..] };
        Assert.Null(sync.Verify(forged, peer, credentials, "receive", recipient, requestNonce, now));
    }

    [Fact]
    public void ProtectedReplicasAreBoundToTheirMirrorCredentials()
    {
        var protection = new FederationReplicaProtection(new EphemeralDataProtectionProvider(),
            NullLogger<FederationReplicaProtection>.Instance);
        const string body = "private config for test";

        var stored = protection.Protect("mirror-one", body);

        Assert.DoesNotContain(body, stored);
        Assert.Equal(body, protection.Read("mirror-one", stored));
        Assert.Null(protection.Read("mirror-two", stored));
        Assert.Null(protection.Read("mirror-one", body));
    }
}
