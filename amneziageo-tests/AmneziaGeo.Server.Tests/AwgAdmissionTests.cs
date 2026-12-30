using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public partial class ServiceTests
{
    [Fact]
    public async Task AwgAdmissionRequiresProtectedMetadataAndRevokesTheInstalledKey()
    {
        var ct = TestContext.Current.CancellationToken;
        var kernel = new Kernel();
        var network = new Ledger();
        network.Links.Add("awg1");
        var folder = Directory.CreateTempSubdirectory("awg-admission-");
        try
        {
            var path = Path.Combine(folder.FullName, "awg1.conf");
            await File.WriteAllTextAsync(path, "[Interface]\nListenPort = 51820\n", ct).ConfigureAwait(false);
            using var bench = new Bench(configure: Configure);
            var config = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example", IsEnabled = true };
            var saved = await bench.Configs.AddAsync(config, ct).ConfigureAwait(false);
            var endpoint = saved.Record!;
            var draft = ClientDefaults.Fresh(endpoint.Id, "first");
            var added = await bench.Clients.AddAsync(draft, ct).ConfigureAwait(false);
            var member = added.Record!;
            var id = member.Id.ToString(CultureInfo.InvariantCulture);
            var second = ClientDefaults.Fresh(endpoint.Id, "second");
            var neighbor = await bench.Clients.AddAsync(second, ct).ConfigureAwait(false);
            var other = neighbor.Record!;
            var access = bench.Services.GetRequiredService<ProfileAdmission>();
            var tickets = new SpeedTickets(bench.Clock);
            var desk = Desk(bench, tickets);
            var point = Point(endpoint);
            var original = await RequestAsync(null, false, false).ConfigureAwait(false);
            var unrestricted = original.TryGetProperty("admission", out _);
            Assert.False(unrestricted);

            var settings = await access.SettingsAsync("awg", id, ct).ConfigureAwait(false);
            var restricted = new ProfileAccessDraft(settings.Stamp, true, true);
            var waiting = await access.SaveAsync("awg", id, restricted, false, ct).ConfigureAwait(false);
            Assert.False(waiting.Bound);
            var firstUpdates = kernel.Updates.SelectMany(change => change.Peers).ToArray();
            Assert.Contains(firstUpdates, peer => peer.PublicKey == member.PublicKey && peer.Remove);
            Assert.DoesNotContain(firstUpdates, peer => peer.PublicKey == member.PublicKey && !peer.Remove);
            Assert.Contains(firstUpdates, peer => peer.PublicKey == other.PublicKey && !peer.Remove);

            var preview = await RequestAsync("first", false, true).ConfigureAwait(false);
            Check(preview, null);
            var issuer = Guid.NewGuid();
            var stamp = new FederationSignedMessage(issuer, "", "");
            var vpnTransport = new VpnTransportRequest(issuer, "awg1", member.Id, 1, "", stamp);
            var linked = new { vpnTransport, connect = true, hwid = "foreign", client = "AmneziaGeo" };
            var data = JsonSerializer.SerializeToUtf8Bytes(linked, Web);
            var token = Token(member.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
            var keyMaterial = PeerToken.Shared(member.PrivateKey, endpoint.PublicKey);
            var sealedPayload = PeerToken.Seal(keyMaterial, token.Nonce!, data, PeerToken.SaysContext);
            var linkedRequest = token with { Says = sealedPayload };
            var denied = await AskAsync(desk, point, linkedRequest).ConfigureAwait(false);
            Assert.Equal(403, denied.Status);
            var noClient = await RequestAsync("first", true, false).ConfigureAwait(false);
            Check(noClient, "amneziageo-required");
            var noDevice = await RequestAsync(null, true, true).ConfigureAwait(false);
            Check(noDevice, "device-id-required");
            var idle = await access.SettingsAsync("awg", id, ct).ConfigureAwait(false);
            Assert.False(idle.Bound);

            kernel.Updates.Clear();
            var connected = await RequestAsync("first", true, true).ConfigureAwait(false);
            var key = Key(connected);
            Assert.NotEqual(member.PresharedKey, key);
            var installed = kernel.Updates.SelectMany(change => change.Peers).ToArray();
            Assert.Contains(installed, peer => peer.PublicKey == member.PublicKey && peer.PresharedKey == key);
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            Assert.DoesNotContain(member.PublicKey, text);
            Assert.DoesNotContain(key, text);
            Assert.Contains(other.PublicKey, text);

            kernel.Updates.Clear();
            var wrong = await RequestAsync("second", true, true).ConfigureAwait(false);
            Check(wrong, "device-mismatch");
            var status = await RequestAsync("first", false, true).ConfigureAwait(false);
            Check(status, null);
            var again = await RequestAsync("first", true, true).ConfigureAwait(false);
            var duplicate = Key(again);
            Assert.Equal(key, duplicate);
            Assert.Empty(kernel.Updates);
            var bound = await access.SettingsAsync("awg", id, ct).ConfigureAwait(false);
            Assert.True(bound.Bound);
            var reset = new ProfileAccessDraft(bound.Stamp, null, null);
            var detached = await access.SaveAsync("awg", id, reset, true, ct).ConfigureAwait(false);
            Assert.False(detached.Bound);
            var removed = kernel.Updates.SelectMany(change => change.Peers).ToArray();
            Assert.Contains(removed, peer => peer.PublicKey == member.PublicKey && peer.Remove);
            Assert.DoesNotContain(removed, peer => peer.PublicKey == member.PublicKey && !peer.Remove);
            var rebound = await RequestAsync("second", true, true).ConfigureAwait(false);
            var updated = Key(rebound);
            Assert.NotEqual(key, updated);
            var refused = await RequestAsync("first", true, true).ConfigureAwait(false);
            Check(refused, "device-mismatch");

            async Task<JsonElement> RequestAsync(
                string? hwid,
                bool connect,
                bool native)
            {
                var proof = Token(member.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
                var client = native ? "AmneziaGeo" : null;
                var says = new { hwid, connect, client };
                var payload = JsonSerializer.SerializeToUtf8Bytes(says, Web);
                var shared = PeerToken.Shared(member.PrivateKey, endpoint.PublicKey);
                var encrypted = PeerToken.Seal(shared, proof.Nonce!, payload, PeerToken.SaysContext);
                var request = proof with { Says = encrypted };
                var reply = await AskAsync(desk, point, request).ConfigureAwait(false);
                Assert.Equal(200, reply.Status);
                return Offered(member, endpoint, request, reply);
            }
        }
        finally
        {
            folder.Delete(true);
        }

        void Configure(IServiceCollection services)
        {
            var options = new InterfaceFileOptions { Directory = folder.FullName };
            var protection = new EphemeralDataProtectionProvider();
            services.AddSingleton<IDataProtectionProvider>(protection);
            services.AddSingleton(options);
            services.AddSingleton<IAwgDevices>(kernel);
            services.AddSingleton<IHostNetwork>(network);
            services.AddSingleton<IAwgAdmission, AwgAdmission>();
            services.AddSingleton<InterfaceFile>();
            services.AddSingleton<ClientHost>();
            services.AddSingleton<EndpointHost>();
            services.AddSingleton<EndpointKeeper>();
            services.AddScoped<ProfileAdmission>();
            services.AddScoped<ProfileAdmissionSync>();
        }

        static string Key(JsonElement features)
        {
            var value = features.GetProperty("admission").GetProperty("credential").GetString();
            Assert.NotNull(value);
            var data = Convert.FromBase64String(value);
            Assert.Equal(32, data.Length);
            return value;
        }

        static void Check(JsonElement features, string? expected)
        {
            var result = features.GetProperty("admission");
            var bind = result.GetProperty("bindDevice").GetBoolean();
            var only = result.GetProperty("amneziaGeoOnly").GetBoolean();
            var reason = result.TryGetProperty("error", out var error) ? error.GetString() : null;
            var key = result.TryGetProperty("credential", out var value) ? value.GetString() : null;
            Assert.True(bind);
            Assert.True(only);
            Assert.Equal(expected, reason);
            Assert.Null(key);
        }
    }
}
