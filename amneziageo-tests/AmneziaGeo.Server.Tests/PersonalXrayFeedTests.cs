using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

[Collection("Xray personal devices")]
public sealed class PersonalXrayFeedTests
{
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
