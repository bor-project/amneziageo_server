using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class NativeXraySubscriptionTests
{
    [Theory]
    [InlineData("vless")]
    [InlineData("vmess")]
    [InlineData("trojan")]
    public void RestrictedInboundHasItsOwnCredential(string protocol)
    {
        var state = new NativeXrayState();
        Add(state, 1, "one", 0);
        Add(state, 2, "two", 1);
        state.Clients.RemoveAt(1);
        var account = state.Clients[0];
        account.InboundIds.Add(2);
        var fields = state.Inbounds[0].Fields with { Protocol = protocol, Flow = "" };
        state.Inbounds[0] = state.Inbounds[0] with { Fields = fields };
        var admission = new XrayAdmissionMap();
        admission.Set(account.Email, 1, null);
        var restricted = state.Build(8443, 0, admissions: admission);
        using var locked = JsonDocument.Parse(restricted!);
        var inbounds = locked.RootElement.GetProperty("inbounds");
        var first = inbounds[0].GetProperty("settings").GetProperty("clients");
        var second = inbounds[1].GetProperty("settings").GetProperty("clients");
        var count = first.GetArrayLength();
        Assert.Equal(0, count);
        var original = second[0].GetProperty("id").GetGuid();
        Assert.Equal(account.Credential, original);
        var random = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var secret = Convert.ToBase64String(random);
        var expected = XrayAdmissionMap.Credential(secret);
        admission.Set(account.Email, 1, secret);
        var granted = state.Build(8443, 0, admissions: admission);
        using var active = JsonDocument.Parse(granted!);
        var clients = active.RootElement.GetProperty("inbounds")[0].GetProperty("settings").GetProperty("clients");
        var key = protocol == "trojan" ? "password" : "id";
        var value = clients[0].GetProperty(key).GetGuid();
        Assert.NotEqual(account.Credential, value);
        Assert.Equal(expected, value);
        admission.Set(account.Email, 1, null);
        var revoked = state.Build(8443, 0, admissions: admission);
        Assert.Equal(restricted, revoked);
    }

    [Fact]
    public async Task SharedHwidSlotIsReleasedOnlyAfterBothProfilesAreUnbound()
    {
        var ct = TestContext.Current.CancellationToken;
        var protection = new EphemeralDataProtectionProvider();
        using var bench = new Bench(configure: services =>
        {
            services.AddSingleton<IDataProtectionProvider>(protection);
            services.AddScoped<ProfileAdmission>();
        });
        var state = new NativeXrayState();
        var first = Add(state, 1, "one", 0);
        var second = Add(state, 2, "two", 1);
        state.Clients.RemoveAt(1);
        state.Clients[0].InboundIds.Add(2);
        bench.Db.XrayInterfaces.AddRange(first, second);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<NativeXrayStore>.Instance;
        var store = new NativeXrayStore(bench.Scopes, protection, logger);
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var profiles = await bench.Db.XrayConfigurations.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var firstId = profiles.Single(row => row.InterfaceId == first.Id).Id.ToString("D");
        var secondId = profiles.Single(row => row.InterfaceId == second.Id).Id.ToString("D");
        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        foreach (var id in new[] { firstId, secondId })
        {
            var settings = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
            var flags = new ProfileAccessDraft(settings.Stamp, true, false);
            await admission.SaveAsync("xray", id, flags, false, ct).ConfigureAwait(false);
        }

        var firstPhone = await admission.AdmitAsync("xray", firstId, "phone", false, true, ct).ConfigureAwait(false);
        Assert.True(firstPhone.Bound);
        var blocked = await admission.AdmitAsync("xray", secondId, "tablet", false, true, ct).ConfigureAwait(false);
        Assert.Equal("device-mismatch", blocked.Error);
        var secondPhone = await admission.AdmitAsync("xray", secondId, "phone", false, true, ct).ConfigureAwait(false);
        Assert.True(secondPhone.Bound);
        Assert.NotEqual(firstPhone.Secret, secondPhone.Secret);
        await UnbindAsync(firstId).ConfigureAwait(false);
        var retained = await admission.AdmitAsync("xray", firstId, "tablet", false, true, ct).ConfigureAwait(false);
        Assert.Equal("device-mismatch", retained.Error);
        await UnbindAsync(secondId).ConfigureAwait(false);
        var cleared = await bench.Db.ProfileAdmissions.AnyAsync(row => row.XrayDeviceHash != null, ct).ConfigureAwait(false);
        Assert.False(cleared);
        var tablet = await admission.AdmitAsync("xray", firstId, "tablet", false, true, ct).ConfigureAwait(false);
        Assert.True(tablet.Bound);

        async Task UnbindAsync(string id)
        {
            var settings = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
            var removal = new ProfileAccessDraft(settings.Stamp, null, null);
            await admission.SaveAsync("xray", id, removal, true, ct).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task HappGetsTheActiveCredentialOnlyOnAuthorizedDownloadsAndCannotUseAnExclusiveProfile(int limit)
    {
        const string host = "subscription.example.org";
        const string subscription = "Gate_Shared";
        var ct = TestContext.Current.CancellationToken;
        var protection = new EphemeralDataProtectionProvider();
        using var bench = new Bench(configure: services =>
        {
            services.AddSingleton<IDataProtectionProvider>(protection);
            services.AddScoped<ProfileAdmission>();
        });
        var state = new NativeXrayState();
        var binding = Add(state, 1, "zulu", 0);
        var client = state.Clients[0];
        var policy = client.Policy with { LimitHwid = limit };
        state.Clients[0] = client with { Policy = policy };
        bench.Db.XrayInterfaces.Add(binding);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [host] };
        await using var app = HelloApplication(bench, settings, protection);
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var store = services.GetRequiredService<NativeXrayStore>();
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var service = services.GetRequiredService<XrayConfigurationService>();
        var request = new XrayImportRequest(binding.Id, binding.Name);
        var account = await service.ImportAsync(request, ct).ConfigureAwait(false);
        var assignment = new XraySubscriptionRequest(subscription);
        await service.SetSubscriptionAsync(account, assignment, true, ct).ConfigureAwait(false);
        var rows = await service.ListAsync(binding.Id, ct).ConfigureAwait(false);
        var item = Assert.Single(rows);
        var id = item.Id.ToString("D");
        var admission = services.GetRequiredService<ProfileAdmission>();
        if (limit == 1)
        {
            var legacy = await DownloadAsync("phone").ConfigureAwait(false);
            Assert.Equal(200, legacy.Status);
            var slots = await bench.Db.XrayDevices.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
            var occupied = Assert.Single(slots);
            Assert.Equal(account, occupied.ClientId);
        }
        var original = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        var draft = new ProfileAccessDraft(original.Stamp, true, false);
        var pending = await admission.SaveAsync("xray", id, draft, false, ct).ConfigureAwait(false);
        Assert.False(pending.Bound);
        var runtime = services.GetRequiredService<IXrayCoreProcess>();
        var core = Assert.IsType<RunningCore>(runtime);
        var saved = client.Credential.ToString("D");
        Assert.NotNull(core.Applied);
        Assert.DoesNotContain(saved, core.Applied);
        var empty = await DownloadAsync(null).ConfigureAwait(false);
        Assert.Equal(404, empty.Status);
        Assert.True(empty.Missing);
        var invalid = await DownloadAsync("a,b").ConfigureAwait(false);
        Assert.Equal(404, invalid.Status);
        Assert.True(invalid.Missing);
        var head = await DownloadAsync("first", head: true).ConfigureAwait(false);
        Assert.Empty(head.Body);
        var after = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        Assert.False(after.Bound);
        var phone = await DownloadAsync("phone").ConfigureAwait(false);
        Assert.Equal(200, phone.Status);
        var duplicated = await bench.Db.XrayDevices.AnyAsync(row => row.ClientId == account, ct).ConfigureAwait(false);
        Assert.False(duplicated);
        var link = new Uri(phone.Body);
        Assert.NotEqual(saved, link.UserInfo);
        Assert.Contains(link.UserInfo, core.Applied);
        var again = await DownloadAsync("phone").ConfigureAwait(false);
        Assert.Equal(phone.Body, again.Body);
        var check = await DownloadAsync("phone", head: true).ConfigureAwait(false);
        Assert.Equal(200, check.Status);
        Assert.Empty(check.Body);
        var rejected = await DownloadAsync("tablet").ConfigureAwait(false);
        Assert.Equal(404, rejected.Status);
        Assert.True(rejected.Denied);
        var otherDevice = await DownloadAsync("tablet", ours: true, mixed: true).ConfigureAwait(false);
        Assert.Equal(404, otherDevice.Status);
        Assert.True(otherDevice.Denied);
        var ownDevice = await DownloadAsync("phone", ours: true, mixed: true).ConfigureAwait(false);
        Assert.Equal(200, ownDevice.Status);
        Assert.Contains("xray-" + id, ownDevice.Body);
        Assert.DoesNotContain(link.UserInfo, ownDevice.Body);
        var ownFile = await DownloadAsync("phone", ours: true, member: true).ConfigureAwait(false);
        Assert.Equal(200, ownFile.Status);
        Assert.DoesNotContain(link.UserInfo, ownFile.Body);
        var otherFile = await DownloadAsync("tablet", ours: true, member: true).ConfigureAwait(false);
        Assert.Equal(404, otherFile.Status);
        Assert.True(otherFile.Denied);
        var attached = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        Assert.True(attached.Bound);
        var clear = new ProfileAccessDraft(attached.Stamp, null, null);
        var unbound = await admission.SaveAsync("xray", id, clear, true, ct).ConfigureAwait(false);
        Assert.False(unbound.Bound);
        Assert.DoesNotContain(link.UserInfo, core.Applied);
        var next = new ProfileAccessDraft(unbound.Stamp, true, true);
        await admission.SaveAsync("xray", id, next, false, ct).ConfigureAwait(false);
        var notOurs = await DownloadAsync("tablet").ConfigureAwait(false);
        Assert.Equal(404, notOurs.Status);
        var native = await DownloadAsync(null, ours: true).ConfigureAwait(false);
        Assert.Equal(200, native.Status);
        var repeat = await DownloadAsync(null, ours: true).ConfigureAwait(false);
        Assert.Equal(native.Body, repeat.Body);
        var (_, encoded) = XrayHelloLinks.Split(native.Body);
        Assert.NotNull(encoded);
        var bytes = Base64Url.DecodeFromChars(encoded);
        var ticket = JsonSerializer.Deserialize<FederationSignedMessage>(bytes, FederationProtocol.Json)!;
        var preview = await HelloAsync(ticket, "first", true, false).ConfigureAwait(false);
        var includes = preview.TryGetProperty("credential", out _);
        Assert.False(includes);
        var blocked = await HelloAsync(ticket, "first", false, true).ConfigureAwait(false);
        var failure = blocked.GetProperty("error").GetString();
        Assert.Equal("amneziageo-required", failure);
        var missing = await HelloAsync(ticket, null, true, true).ConfigureAwait(false);
        var error = missing.GetProperty("error").GetString();
        Assert.Equal("device-id-required", error);
        var allowed = await HelloAsync(ticket, "tablet", true, true).ConfigureAwait(false);
        var granted = allowed.GetProperty("credential").GetString()!;
        var rebound = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        Assert.True(rebound.Bound);
        Assert.Contains(granted, core.Applied);
        Assert.NotEqual(link.UserInfo, granted);
        Assert.NotEqual(saved, granted);
        var other = await HelloAsync(ticket, "first", true, true).ConfigureAwait(false);
        var denied = other.GetProperty("error").GetString();
        Assert.Equal("device-mismatch", denied);

        var exclusive = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        var allowHapp = new ProfileAccessDraft(exclusive.Stamp, true, false);
        await admission.SaveAsync("xray", id, allowHapp, false, ct).ConfigureAwait(false);
        Assert.DoesNotContain(granted, core.Applied);
        var shared = await DownloadAsync("tablet").ConfigureAwait(false);
        Assert.Equal(200, shared.Status);
        var prior = new Uri(shared.Body);
        Assert.Contains(prior.UserInfo, core.Applied);
        var active = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        var requireApp = new ProfileAccessDraft(active.Stamp, false, true);
        var switched = await admission.SaveAsync("xray", id, requireApp, false, ct).ConfigureAwait(false);
        Assert.False(switched.Bound);
        Assert.DoesNotContain(prior.UserInfo, core.Applied);
        var filtered = await DownloadAsync("tablet").ConfigureAwait(false);
        Assert.Equal(404, filtered.Status);
        var deviceId = limit > 0 ? "third" : null;
        var confirmed = await HelloAsync(ticket, deviceId, true, true).ConfigureAwait(false);
        var current = confirmed.GetProperty("credential").GetString()!;
        Assert.NotEqual(prior.UserInfo, current);
        Assert.Contains(current, core.Applied);
        if (limit > 0)
        {
            var full = await HelloAsync(ticket, "fourth", true, true).ConfigureAwait(false);
            var reason = full.GetProperty("error").GetString();
            Assert.Equal("device-mismatch", reason);
            var noGrant = full.TryGetProperty("credential", out _);
            Assert.False(noGrant);
        }

        async Task<(int Status, string Body, bool Missing, bool Denied)> DownloadAsync(
            string? device,
            bool head = false,
            bool ours = false,
            bool mixed = false,
            bool member = false)
        {
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            context.Request.Host = new HostString(host);
            context.Request.Scheme = "https";
            context.Request.Method = head ? "HEAD" : "GET";
            context.Request.Path = settings.Prefix + subscription + (member ? "/xray-" + id : "");
            var format = mixed ? "?format=mixed" : member ? "" : "?format=xray-plain";
            context.Request.QueryString = new QueryString(format);
            if (device is not null)
            {
                context.Request.Headers["X-Hwid"] = device;
            }
            if (ours)
            {
                context.Request.Headers["X-AmneziaGeo-Client"] = "1";
            }
            using var output = new MemoryStream();
            context.Response.Body = output;
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            await SubscriptionAnswer.WriteAsync(context, settings, scopes).ConfigureAwait(false);
            var contents = output.ToArray();
            var text = Encoding.UTF8.GetString(contents);
            var headers = context.Response.Headers;
            var vary = headers.Vary.ToString();
            Assert.Contains("X-Hwid", vary);
            Assert.Contains("X-AmneziaGeo-Client", vary);
            var unsupported = headers["x-hwid-not-supported"] == "true";
            var refused = headers["x-hwid-limit-reached"] == "true";
            return (context.Response.StatusCode, text, unsupported, refused);
        }

        async Task<JsonElement> HelloAsync(
            FederationSignedMessage document,
            string? device,
            bool ours,
            bool connect)
        {
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            var panel = services.GetRequiredService<PanelSettings>();
            context.Request.Host = new HostString(host, panel.Port);
            context.Request.Scheme = "https";
            context.Request.Method = "POST";
            context.Request.Path = ServiceDesk.HelloPath;
            if (ours)
            {
                context.Request.Headers["X-AmneziaGeo-Client"] = "1";
            }
            if (connect)
            {
                context.Request.Headers["X-AmneziaGeo-Connect"] = "1";
            }
            if (device is not null)
            {
                context.Request.Headers["X-Hwid"] = device;
            }
            var nonce = FederationSignatures.NewNonce();
            var body = new XrayHelloRequest(document, nonce);
            var hello = services.GetRequiredService<XrayHelloOffer>();
            var result = await hello.OfferAsync(context, body, ct).ConfigureAwait(false);
            var value = Assert.IsAssignableFrom<IValueHttpResult>(result);
            var signed = Assert.IsType<FederationSignedMessage>(value.Value);
            var identity = services.GetRequiredService<FederationStore>();
            var server = await identity.GetSigningIdentityAsync(ct).ConfigureAwait(false);
            var key = FederationSignatures.PublicKey(server);
            var signatures = services.GetRequiredService<FederationSignatures>();
            var publicKey = signatures.ReadPublicKey(key)!;
            var verified = signatures.VerifyDocument<XrayHelloAnswer>(signed, publicKey, 524288);
            Assert.NotNull(verified?.Offer);
            Assert.Equal(nonce, verified.Nonce);
            if (verified.Offer.Features.TryGetValue(FeatureNames.Subscription, out var subscriptionOffer))
            {
                var offer = Assert.IsType<JsonElement>(subscriptionOffer);
                var source = offer.Deserialize<SubscriptionFeature>(FederationProtocol.Json)!;
                var expected = SubscriptionAnswer.ConfigRevision(native.Body);
                Assert.Equal(expected, source.ConfigurationRevision);
                var payload = Encoding.UTF8.GetBytes(native.Body);
                var encoded = Convert.ToBase64String(payload);
                var revision = SubscriptionAnswer.Revision(encoded);
                Assert.Equal(revision, source.Revision);
            }
            return Assert.IsType<JsonElement>(verified.Offer.Features["admission"]);
        }
    }
}
