using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Crypto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed partial class FederationNodesTests
{
    [Fact]
    public async Task PersonalExchangeRequiresTheSignedPairAndRejectsReplays()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new Node("service", "amnezia");
        using var owner = new Node("owner", "amnezia");
        var role = new FederationRole("amnezia", "send");
        await PairNodesAsync(provider, owner, [role], ct).ConfigureAwait(false);
        var channel = new PersonalChannel(provider, owner);
        var request = new DelegationRequest("catalog");

        var reply = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Equal("ok", reply?.Status);
        Assert.Equal(PersonalChannel.Marker, reply?.Body);
        Assert.Equal(1, channel.Calls);
        var state = await provider.Store.FindExchangeAsync(owner.Id, ct).ConfigureAwait(false);
        Assert.Equal(owner.Id, channel.Peer);
        Assert.Equal(state!.Credentials!.LinkId, channel.Link);
        Assert.Equal(request, channel.Received);

        var envelope = channel.Outgoing!;
        var document = Base64Url.DecodeFromChars(envelope.Payload);
        var question = JsonSerializer.Deserialize<PersonalExchangeRequest>(document, FederationProtocol.Json)!;
        var answer = channel.Incoming!;
        var bytes = Base64Url.DecodeFromChars(answer.Payload);
        var payload = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain(PersonalChannel.Marker, payload);
        var repeat = await channel.SubmitAsync(envelope, "https", ct).ConfigureAwait(false);
        Assert.Null(repeat);

        var signer = await owner.Store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var other = await provider.Store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var fresh = question with { Nonce = PeerToken.Nonce() };
        var signed = FederationSignatures.SignDocument(signer, fresh);
        var plain = await channel.SubmitAsync(signed, "http", ct).ConfigureAwait(false);
        Assert.Null(plain);
        var tampered = signed with { Signature = envelope.Signature };
        var refused = await channel.SubmitAsync(tampered, "https", ct).ConfigureAwait(false);
        Assert.Null(refused);
        var forged = FederationSignatures.SignDocument(other, fresh) with { SenderId = owner.Id };
        var wrongKey = await channel.SubmitAsync(forged, "https", ct).ConfigureAwait(false);
        Assert.Null(wrongKey);

        var zero = new byte[Curve25519.KeySize];
        var invalidKey = Convert.ToBase64String(zero);
        var variants = new[]
        {
            fresh with { SenderId = provider.Id },
            fresh with { RecipientId = Guid.NewGuid() },
            fresh with { Purpose = "other" },
            fresh with { LinkId = "other" },
            fresh with { SentAt = DateTimeOffset.UtcNow.AddMinutes(-4) },
            fresh with { SentAt = DateTimeOffset.UtcNow.AddMinutes(4) },
            fresh with { Nonce = "" },
            fresh with { PublicKey = invalidKey },
        };
        foreach (var variant in variants)
        {
            var invalid = variant with { Nonce = variant.Nonce.Length == 0 ? "" : PeerToken.Nonce() };
            var message = FederationSignatures.SignDocument(signer, invalid);
            var rejected = await channel.SubmitAsync(message, "https", ct).ConfigureAwait(false);
            Assert.Null(rejected);
        }

        Assert.Equal(1, channel.Calls);
        var accepted = await channel.SubmitAsync(signed, "https", ct).ConfigureAwait(false);
        Assert.NotNull(accepted);
        Assert.Equal(2, channel.Calls);
    }

    [Fact]
    public async Task PersonalExchangeDiscardsUnrelatedRepliesAndChangesToEitherLink()
    {
        var ct = TestContext.Current.CancellationToken;
        using var provider = new Node("service", "amnezia");
        using var owner = new Node("owner", "amnezia");
        var role = new FederationRole("amnezia", "send");
        await PairNodesAsync(provider, owner, [role], ct).ConfigureAwait(false);
        var channel = new PersonalChannel(provider, owner);
        var request = new DelegationRequest("catalog");
        var original = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Equal(PersonalChannel.Marker, original?.Body);
        var response = channel.Incoming!;

        channel.Change = _ => response;
        var unrelated = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Null(unrelated);
        channel.Change = answer => answer with { Signature = response.Signature };
        var tampered = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Null(tampered);
        channel.Change = null;

        var local = await owner.Store.FindExchangeAsync(provider.Id, ct).ConfigureAwait(false);
        var remote = await provider.Store.FindExchangeAsync(owner.Id, ct).ConfigureAwait(false);
        var localTime = local!.Peer.PairedUtc;
        var remoteTime = remote!.Peer.PairedUtc;
        channel.AfterReply = () => owner.Store.SetEnabledAsync(provider.Id, localTime, false, ct);
        var stale = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Null(stale);
        Assert.NotNull(channel.Incoming);
        Assert.Equal(4, channel.Calls);

        channel.AfterReply = null;
        var paused = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Null(paused);
        var restored = await owner.Store.SetEnabledAsync(provider.Id, localTime, true, ct).ConfigureAwait(false);
        Assert.True(restored);
        channel.DuringReply = () => provider.Store.SetEnabledAsync(owner.Id, remoteTime, false, ct);
        var disabled = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Null(disabled);
        Assert.Null(channel.Incoming);
        Assert.Equal(5, channel.Calls);

        channel.DuringReply = null;
        var denied = await channel.Exchange.SendAsync(provider.Id, request, ct).ConfigureAwait(false);
        Assert.Null(denied);
        Assert.Equal(5, channel.Calls);
    }

    private sealed class PersonalChannel : IFederationTransport, IPersonalReceiver
    {
        internal const string Marker = "personal-test-response";
        private readonly Node _provider;
        private readonly FederationSignatures _signatures;

        /// <summary>
        /// ctor
        /// </summary>
        public PersonalChannel(Node provider, Node owner)
        {
            _provider = provider;
            _signatures = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
            Exchange = new PersonalExchange(
                owner.Store,
                this,
                _signatures,
                TimeProvider.System,
                NullLogger<PersonalExchange>.Instance);
        }

        internal PersonalExchange Exchange { get; }
        internal int Calls { get; private set; }
        internal Guid Peer { get; private set; }
        internal string? Link { get; private set; }
        internal DelegationRequest? Received { get; private set; }
        internal FederationSignedMessage? Incoming { get; private set; }
        internal FederationSignedMessage? Outgoing { get; private set; }
        internal Func<FederationSignedMessage, FederationSignedMessage>? Change { get; set; }
        internal Func<Task<bool>>? DuringReply { get; set; }
        internal Func<Task<bool>>? AfterReply { get; set; }

        public async Task<DelegationReply?> ReceiveAsync(
            Guid peerId,
            string linkId,
            DelegationRequest request,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            Peer = peerId;
            Link = linkId;
            Received = request;
            if (DuringReply is not null)
            {
                var changed = await DuringReply().ConfigureAwait(false);
                Assert.True(changed);
            }

            return new DelegationReply("ok", Body: Marker);
        }

        public async Task<FederationReply<T>?> CallAsync<T>(
            Uri panel,
            string action,
            string? token,
            object? body,
            CancellationToken ct,
            int maxResponseBytes)
        {
            Assert.Equal(_provider.Address, panel.AbsoluteUri);
            Assert.Equal("personal", action);
            Assert.Null(token);
            Outgoing = Assert.IsType<FederationSignedMessage>(body);
            Incoming = await SubmitAsync(Outgoing, "https", ct).ConfigureAwait(false);
            if (Incoming is null)
            {
                return new FederationReply<T>(HttpStatusCode.Forbidden, default);
            }

            if (AfterReply is not null)
            {
                var changed = await AfterReply().ConfigureAwait(false);
                Assert.True(changed);
            }

            var response = Change?.Invoke(Incoming) ?? Incoming;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(response, FederationProtocol.Json);
            Assert.True(bytes.Length <= maxResponseBytes);
            var result = JsonSerializer.Deserialize<T>(bytes, FederationProtocol.Json);
            return new FederationReply<T>(HttpStatusCode.OK, result);
        }

        internal async Task<FederationSignedMessage?> SubmitAsync(
            FederationSignedMessage envelope,
            string scheme,
            CancellationToken ct)
        {
            var http = new DefaultHttpContext();
            http.Request.Scheme = scheme;
            var response = await PersonalExchangeEndpoint.AcceptAsync(
                http,
                envelope,
                _provider.Store,
                _signatures,
                TimeProvider.System,
                this,
                ct).ConfigureAwait(false);
            var cache = http.Response.Headers.CacheControl.ToString();
            Assert.Equal("no-store", cache);
            if (response is IValueHttpResult { Value: FederationSignedMessage signed })
            {
                return signed;
            }

            var denied = Assert.IsAssignableFrom<IStatusCodeHttpResult>(response);
            Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
            return null;
        }
    }
}
