using System.Buffers.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

[Collection("Xray personal devices")]
public sealed class PersonalXrayFeedTests
{
    [Fact]
    public async Task RestrictedPersonalTicketUsesTheProfileIdAndNeverGrantsSubscriptionAccess()
    {
        const string host = "subscription.example.org";
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: RegisterAdmission);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 9443, ct).ConfigureAwait(false);
        var profile = await GrantAsync(bench, inbound, ct).ConfigureAwait(false);
        var services = bench.Services;
        var admission = services.GetRequiredService<ProfileAdmission>();
        var id = profile.Id.ToString("D");
        var previous = await admission.SettingsAsync("personal", id, ct).ConfigureAwait(false);
        var draft = new ProfileAccessDraft(previous.Stamp, true, true);
        await admission.SaveAsync("personal", id, draft, false, ct).ConfigureAwait(false);
        var source = services.GetRequiredKeyedService<IPersonalFileSource>(AccessProtocol.Xray);
        var first = await source.ReadAsync(profile, host, ct).ConfigureAwait(false);
        var again = await source.ReadAsync(profile, host, ct).ConfigureAwait(false);
        Assert.NotNull(first);
        Assert.Equal(first.Body, again?.Body);
        var (raw, encoded) = XrayHelloLinks.Split(first.Body);
        Assert.NotNull(encoded);
        var bytes = Base64Url.DecodeFromChars(encoded);
        var ticket = JsonSerializer.Deserialize<FederationSignedMessage>(bytes, FederationProtocol.Json)!;
        var panel = services.GetRequiredService<PanelSettings>();
        var hello = services.GetRequiredService<XrayHelloOffer>();
        var signer = services.GetRequiredService<FederationSignatures>();
        var servers = services.GetRequiredService<FederationStore>();
        var identity = await servers.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var key = FederationSignatures.PublicKey(identity);
        var publicKey = signer.ReadPublicKey(key)!;
        var allowed = await ConnectAsync("phone").ConfigureAwait(false);
        Assert.NotNull(allowed.Offer);
        Assert.Equal(profile.Id, allowed.Profile);
        Assert.DoesNotContain(FeatureNames.Subscription, allowed.Offer.Features.Keys);
        var decision = Assert.IsType<JsonElement>(allowed.Offer.Features["admission"]);
        var token = decision.GetProperty("credential").GetString();
        Assert.NotNull(token);
        Assert.DoesNotContain(token, raw);
        var rejected = await ConnectAsync("tablet").ConfigureAwait(false);
        var denial = Assert.IsType<JsonElement>(rejected.Offer!.Features["admission"]);
        var reason = denial.GetProperty("error").GetString();
        Assert.Equal("device-mismatch", reason);
        await bench.Db.PersonalProfiles.ExecuteUpdateAsync(
            update => update.SetProperty(row => row.Retiring, true), ct).ConfigureAwait(false);
        var retired = await ConnectAsync("phone").ConfigureAwait(false);
        Assert.Equal("revoked", retired.Status);
        Assert.Null(retired.Offer);

        async Task<XrayHelloAnswer> ConnectAsync(string hwid)
        {
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            context.Request.Host = new HostString(host, panel.Port);
            context.Request.Scheme = "https";
            context.Request.Method = "POST";
            context.Request.Path = ServiceDesk.HelloPath;
            context.Request.Headers["X-AmneziaGeo-Client"] = "1";
            context.Request.Headers["X-AmneziaGeo-Connect"] = "1";
            context.Request.Headers["X-Hwid"] = hwid;
            var nonce = FederationSignatures.NewNonce();
            var body = new XrayHelloRequest(ticket, nonce);
            var result = await hello.OfferAsync(context, body, ct).ConfigureAwait(false);
            var response = Assert.IsAssignableFrom<IValueHttpResult>(result);
            var signed = Assert.IsType<FederationSignedMessage>(response.Value);
            var verified = signer.VerifyDocument<XrayHelloAnswer>(signed, publicKey, 524288);
            Assert.NotNull(verified);
            Assert.Equal(nonce, verified.Nonce);
            return verified;
        }

    }

    [Fact]
    public async Task HappGetsOnlyTheCredentialAllowedByTheCurrentPersonalHwidPolicy()
    {
        const string host = "subscription.example.org";
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: RegisterAdmission);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 9443, ct).ConfigureAwait(false);
        var profile = await GrantAsync(bench, inbound, ct).ConfigureAwait(false);
        var source = bench.Services.GetRequiredKeyedService<IPersonalFileSource>(AccessProtocol.Xray);
        var happ = Assert.IsAssignableFrom<IPersonalHappFileSource>(source);
        var open = await happ.ReadHappAsync(profile, host, null, true, ct).ConfigureAwait(false);
        Assert.NotNull(open.File);

        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        var id = profile.Id.ToString("D");
        var previous = await admission.SettingsAsync("personal", id, ct).ConfigureAwait(false);
        var bind = new ProfileAccessDraft(previous.Stamp, true, false);
        await admission.SaveAsync("personal", id, bind, false, ct).ConfigureAwait(false);
        var missing = await happ.ReadHappAsync(profile, host, null, true, ct).ConfigureAwait(false);
        Assert.Equal("device-id-required", missing.Error);
        Assert.Null(missing.File);
        var admitted = await happ.ReadHappAsync(profile, host, "happ-hwid", true, ct).ConfigureAwait(false);
        Assert.NotNull(admitted.File);
        Assert.NotEqual(open.File.Body, admitted.File.Body);
        var (_, ticket) = XrayHelloLinks.Split(admitted.File.Body);
        Assert.Null(ticket);
        var mismatch = await happ.ReadHappAsync(profile, host, "other-hwid", true, ct).ConfigureAwait(false);
        Assert.Equal("device-mismatch", mismatch.Error);
        Assert.Null(mismatch.File);

        var current = await admission.SettingsAsync("personal", id, ct).ConfigureAwait(false);
        var only = new ProfileAccessDraft(current.Stamp, true, true);
        await admission.SaveAsync("personal", id, only, false, ct).ConfigureAwait(false);
        var denied = await happ.ReadHappAsync(profile, host, "happ-hwid", true, ct).ConfigureAwait(false);
        Assert.Equal("amneziageo-required", denied.Error);
        Assert.Null(denied.File);
    }

    private static void RegisterAdmission(IServiceCollection services)
    {
        PersonalXrayFixture.AddServices(services);
        var configuration = new ConfigurationManager();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddScoped<ProfileAdmission>();
        services.AddScoped<ProfileAdmissionSync>();
        services.AddSingleton<XrayAdmissionTickets>();
        services.AddSingleton<PanelSettings>();
        services.AddSingleton<SubscriptionState>();
        services.AddSingleton<CertificateSelection>();
        services.AddSingleton<FederationSignatures>();
        services.AddScoped<XrayHelloOffer>();
        services.AddScoped<XrayHelloFeatures>();
        services.AddScoped<IXraySubscriptionSource>(scope => scope.GetRequiredService<XrayConfigurationService>());
        services.AddKeyedScoped<IPersonalFileSource, PersonalXrayFileSource>(AccessProtocol.Xray);
    }

    [Fact]
    public async Task PublishesOnlyVisibleVariantsInAStableOrderAndHonorsHostGrants()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var interfaces = bench.Services.GetRequiredService<XrayInterfaceService>();
        var inventory = await interfaces.ListAsync(true, ct).ConfigureAwait(false);
        var item = Assert.Single(inventory.Items);
        var empty = Array.Empty<int>();
        var backupAddresses = new[] { "b.example.org" };
        var primaryAddresses = new[] { "a.example.org", "a.example.org:445" };
        var hiddenAddresses = new[] { "private.example.org" };
        var disabledAddresses = new[] { "disabled.example.org" };
        var backup = new XrayHostGroup("backup", empty, backupAddresses, 444, false, SortOrder: 2);
        var primary = new XrayHostGroup("primary", empty, primaryAddresses, 443, false, SortOrder: 1);
        var hidden = new XrayHostGroup("hidden", empty, hiddenAddresses, 446, false, Hidden: true);
        var disabled = new XrayHostGroup("disabled", empty, disabledAddresses, 447, true);
        var fields = item.Fields! with { PublishedVariants = [backup, hidden, primary, disabled] };
        var edit = new XrayInterfaceRequest(inbound, "edit", item.PanelId, item.InboundId,
            fields, null, item.Revision, null);
        var review = await interfaces.PreviewAsync(edit, ct).ConfigureAwait(false);
        var change = edit with { Revision = review.Revision };
        var applied = await interfaces.ApplyAsync(change, ct).ConfigureAwait(false);
        Assert.Equal("recorded", applied.State);

        var profile = await GrantAsync(bench, inbound, ct).ConfigureAwait(false);
        var source = ActivatorUtilities.CreateInstance<PersonalXrayFileSource>(bench.Services);
        var first = await bench.Db.AloneAsync(() => source.ReadAsync(profile, "test.example.org", ct), ct)
            .ConfigureAwait(false);
        Assert.NotNull(first);
        var repeated = await source.ReadAsync(profile, "other.example.org", ct).ConfigureAwait(false);
        var stable = first.Body == repeated?.Body;
        Assert.True(stable);
        var endpoints = Addresses(first.Body);
        var expected = new[] { "server.example.org:8443", "a.example.org:443", "a.example.org:445", "b.example.org:444" };
        Assert.Equal(expected, endpoints);

        var runtime = bench.Services.GetRequiredService<NativeXrayRuntime>();
        var state = await runtime.ReadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(state.Clients);
        var row = Assert.Single(state.Inbounds);
        var identity = new XrayClientIdentity(state.PanelId, account.Email, account.Credential);
        var clients = bench.Services.GetRequiredService<IXrayClientPolicyWriter>();
        var targets = new Dictionary<int, string> { [row.Id] = row.Tag };
        var policy = account.Policy with { HostIds = ["backup"] };
        var result = await clients.SetPolicyAsync(identity, policy, targets, null, ct).ConfigureAwait(false);
        Assert.Equal(XrayChangeState.Recorded, result.State);
        var restricted = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.NotNull(restricted);
        var remaining = Addresses(restricted.Body);
        var address = Assert.Single(remaining);
        Assert.Equal("b.example.org:444", address);
    }

    [Fact]
    public async Task RejectsWrongDeviceInactiveAccountAndRetiringBinding()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 9443, ct).ConfigureAwait(false);
        var profile = await GrantAsync(bench, inbound, ct).ConfigureAwait(false);
        var source = ActivatorUtilities.CreateInstance<PersonalXrayFileSource>(bench.Services);
        var allowed = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.NotNull(allowed);
        var client = await bench.Db.XrayClients.SingleAsync(ct).ConfigureAwait(false);
        client.PersonalDeviceId = null;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var other = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.Null(other);
        client.PersonalDeviceId = profile.DeviceId;
        var local = profile.ServerId;
        profile.ServerId = Guid.NewGuid();
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var remote = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.Null(remote);
        profile.ServerId = local;
        var policy = await bench.Db.XrayClientPolicies.SingleAsync(ct).ConfigureAwait(false);
        policy.Enabled = false;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var blocked = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.Null(blocked);
        policy.Enabled = true;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var restored = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.NotNull(restored);
        var changed = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        changed.Generation++;
        var stale = await source.ReadAsync(changed, "test.example.org", ct).ConfigureAwait(false);
        Assert.Null(stale);
        await bench.Db.PersonalProfiles.ExecuteUpdateAsync(
            update => update.SetProperty(row => row.Retiring, true), ct).ConfigureAwait(false);
        var retired = await source.ReadAsync(profile, "test.example.org", ct).ConfigureAwait(false);
        Assert.Null(retired);
    }

    private static string[] Addresses(string body)
    {
        var links = body.Split('\n');
        var result = new List<string>();
        foreach (var link in links)
        {
            var uri = XraySubscriptionMember.VlessAddress(link);
            Assert.NotNull(uri);
            var endpoint = $"{uri.Host}:{uri.Port}";
            result.Add(endpoint);
        }
        return [.. result];
    }

    private static async Task<PersonalProfileEntity> GrantAsync(
        Bench bench,
        Guid inbound,
        CancellationToken ct)
    {
        var servers = bench.Services.GetRequiredService<FederationStore>();
        var server = await servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var owner = new PersonalOwnerEntity { Id = Guid.NewGuid(), Name = "home", Revision = 1 };
        var device = new PersonalDeviceEntity
        {
            Id = Guid.NewGuid(),
            OwnerId = owner.Id,
            Name = "phone",
            HardwareHash = Guid.NewGuid().ToString("N"),
            Allowed = true,
        };
        var profile = new PersonalProfileEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = device.Id,
            ServerId = server,
            InterfaceId = inbound.ToString("D"),
            Protocol = AccessProtocol.Xray,
            Generation = 1,
            BindingId = Guid.NewGuid().ToString("D"),
            Allowed = true,
            PendingAction = AssignmentAction.Create,
        };
        bench.Db.PersonalOwners.Add(owner);
        bench.Db.PersonalDevices.Add(device);
        bench.Db.PersonalProfiles.Add(profile);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var provisioner = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        var grant = new PersonalGrant(profile.Id, device.Id, server, profile.InterfaceId,
            profile.BindingId, owner.Name, device.Name, null);
        await provisioner.EnsureAsync(grant, ct).ConfigureAwait(false);
        var assignments = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var confirmed = await bench.Db.AloneAsync(() => assignments.ConfirmAsync(profile.Id,
            profile.Generation, AssignmentAction.Create, profile.BindingId, ct), ct).ConfigureAwait(false);
        Assert.True(confirmed);
        return profile;
    }
}
