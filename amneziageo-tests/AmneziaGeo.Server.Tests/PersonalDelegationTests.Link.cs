using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    private sealed class DelegationLink : IFederationTransport
    {
        private const string ProviderAddress = "https://provider.example.test/";
        private const string PublisherAddress = "https://publisher.example.test/";
        private Bench? _provider;

        internal bool Disconnected { get; set; }
        internal HttpClient? Https { get; set; }
        internal bool LoseAcknowledgement { get; set; }
        internal Func<DelegationRequest, Task>? AfterDelivery { get; set; }
        internal Guid PublisherId { get; private set; }
        internal Guid ProviderId { get; private set; }

        internal void Configure(IServiceCollection services)
        {
            FeedServices(services);
            services.AddSingleton<FederationSignatures>();
            services.AddSingleton<IFederationTransport>(this);
            services.AddPersonalDelegation();
        }

        internal ServiceProvider Reopen(Bench publisher)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(publisher.Clock);
            services.AddServerDatabase(publisher.DatabasePath, publisher.Options);
            Configure(services);
            return services.BuildServiceProvider();
        }

        internal async Task ConnectAsync(
            Bench publisher,
            Bench provider,
            CancellationToken ct)
        {
            _provider = provider;
            var sender = provider.Services.GetRequiredService<FederationStore>();
            var receiver = publisher.Services.GetRequiredService<FederationStore>();
            var service = await sender.GetSigningIdentityAsync(ct).ConfigureAwait(false);
            var issuer = await receiver.GetSigningIdentityAsync(ct).ConfigureAwait(false);
            ProviderId = service.ServerId;
            PublisherId = issuer.ServerId;
            Assert.NotEqual(ProviderId, PublisherId);
            var invitation = NewKey();
            var linkId = FederationSignatures.LinkId(invitation);
            var now = provider.Clock.Now;
            var send = new[] { new FederationRole("amnezia", "send", true) };
            var receive = FederationProtocol.Invert(send);
            var offering = JsonSerializer.Serialize(send, FederationProtocol.Json);
            var consuming = JsonSerializer.Serialize(receive, FederationProtocol.Json);
            var publisherKey = Credentials(issuer);
            var providerKey = Credentials(service);
            var outbound = await sender.AddPeerAsync(PublisherId, PublisherAddress, offering, now, ct, publisherKey)
                .ConfigureAwait(false);
            var inbound = await receiver.AddPeerAsync(ProviderId, ProviderAddress, consuming, now, ct, providerKey)
                .ConfigureAwait(false);
            Assert.True(outbound);
            Assert.True(inbound);

            FederationCredentials Credentials(FederationSigningIdentity identity)
            {
                var publicKey = FederationSignatures.PublicKey(identity);
                var key = Base64Url.DecodeFromChars(publicKey);
                return new FederationCredentials(linkId, key);
            }
        }

        public async Task<FederationReply<T>?> CallAsync<T>(
            Uri panel,
            string action,
            string? token,
            object? body,
            CancellationToken ct,
            int maxResponseBytes)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(ProviderAddress, panel.AbsoluteUri);
            Assert.Equal("personal", action);
            Assert.Null(token);
            var signed = Assert.IsType<FederationSignedMessage>(body);
            if (Disconnected)
            {
                return null;
            }

            if (Https is { } client)
            {
                using var wire = await client.PostAsJsonAsync("/api/federation/exchange/personal", signed, ct)
                    .ConfigureAwait(false);
                var response = wire.IsSuccessStatusCode
                    ? await wire.Content.ReadFromJsonAsync<T>(FederationProtocol.Json, ct).ConfigureAwait(false)
                    : default;
                return new FederationReply<T>(wire.StatusCode, response);
            }

            var request = Base64Url.DecodeFromChars(signed.Payload);
            var envelope = JsonSerializer.Deserialize<PersonalExchangeRequest>(request, FederationProtocol.Json);
            Assert.NotNull(envelope);
            using var scope = _provider!.Scopes.CreateScope();
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<FederationStore>();
            var signatures = services.GetRequiredService<FederationSignatures>();
            var clock = services.GetRequiredService<TimeProvider>();
            var receiver = services.GetRequiredService<IPersonalReceiver>();
            var http = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            http.Request.Scheme = "https";
            var result = await PersonalExchangeEndpoint.AcceptAsync(
                http, signed, store, signatures, clock, receiver, ct).ConfigureAwait(false);
            if (result is not IValueHttpResult { Value: FederationSignedMessage reply })
            {
                return new FederationReply<T>(HttpStatusCode.Forbidden, default);
            }

            if (AfterDelivery is { } delivered)
            {
                await delivered(envelope.Request).ConfigureAwait(false);
            }

            if (LoseAcknowledgement && envelope.Request.Action != "catalog")
            {
                return null;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, FederationProtocol.Json);
            Assert.True(bytes.Length <= maxResponseBytes);
            var message = JsonSerializer.Deserialize<T>(bytes, FederationProtocol.Json);
            return new FederationReply<T>(HttpStatusCode.OK, message);
        }
    }
}
