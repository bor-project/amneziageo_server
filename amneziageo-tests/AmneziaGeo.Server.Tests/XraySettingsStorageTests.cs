using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class XraySettingsStorageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingHeaderDoesNotEraseSavedSettingsOrClientPolicies(bool hasInbound)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var protection = new EphemeralDataProtectionProvider();
        var logger = NullLogger<NativeXrayStore>.Instance;
        var store = new NativeXrayStore(bench.Scopes, protection, logger);
        var state = new NativeXrayState();
        if (hasInbound)
        {
            var fields = Fields();
            var inbound = new NativeXrayInbound(3, "ag-old", fields, true);
            state.Inbounds.Add(inbound);
            state.NextId = 4;
        }
        else
        {
            var credential = Guid.NewGuid();
            var policy = new XrayClientPolicy(true, 0, 100, 1, "test", 2, null);
            var member = new NativeXrayClient("user", credential, policy, [], DeviceHashes: ["device"]);
            state.Clients.Add(member);
        }
        await store.SaveAsync(state, ct).ConfigureAwait(false);
        var header = await db.XrayCore.SingleAsync(ct).ConfigureAwait(false);
        db.XrayCore.Remove(header);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var restart = new NativeXrayStore(bench.Scopes, protection, logger);
        var error = await Assert.ThrowsAsync<XrayFailure>(() => restart.LoadAsync(ct)).ConfigureAwait(false);
        Assert.Equal("xray-settings", error.Code);
        var replaced = await db.XrayCore.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(replaced);
        if (hasInbound)
        {
            var variant = await db.XrayVariants.SingleAsync(ct).ConfigureAwait(false);
            Assert.Equal("edge", variant.Id);
        }
        else
        {
            var device = await db.XrayDevices.SingleAsync(ct).ConfigureAwait(false);
            Assert.Equal("device", device.DeviceHash);
        }
    }

    [Fact]
    public async Task UpgradesThePanelsOwnProtectedSnapshotAndKeepsMembershipsAndAccessRestrictions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var protection = new EphemeralDataProtectionProvider();
        var previous = new NativeXrayState { NextId = 4 };
        var fields = Fields();
        var inbound = new NativeXrayInbound(3, "ag-old", fields, true);
        previous.Inbounds.Add(inbound);
        var credential = Guid.NewGuid();
        var policy = new XrayClientPolicy(true, -3600000, 9007199254740993, 5, "friends", 2, ["edge"]);
        var owners = new Dictionary<string, int> { ["edge"] = 3 };
        var member = new NativeXrayClient("user", credential, policy, [3], 78, 16, 200, ["device"], owners);
        previous.Clients.Add(member);
        var identity = Guid.NewGuid();
        var clientId = Guid.NewGuid();
        var configurationId = Guid.NewGuid();
        var endpoint = new XrayInterfaceEntity
        {
            Id = identity, InboundId = 3, Tag = inbound.Tag, PanelId = previous.PanelId, Name = fields.Name,
            PublishedHost = fields.PublishedHost, Managed = true
        };
        var id = clientId.ToString("N");
        var clientKeys = protection.CreateProtector("AmneziaGeo.Xray.ClientCredential.v1", id);
        var raw = credential.ToString("D");
        var account = new XrayClientEntity
        {
            Id = clientId, PanelId = previous.PanelId, ProviderEmail = member.Email, Name = "Existing",
            SubscriptionId = "Existing_ID", Credential = clientKeys.Protect(raw)
        };
        var link = new XrayConfigurationEntity { Id = configurationId, Client = account, InterfaceId = identity, Ready = true };
        db.XrayInterfaces.Add(endpoint);
        db.XrayConfigurations.Add(link);
        var original = JsonSerializer.Serialize(previous);
        var protector = protection.CreateProtector("AmneziaGeo.Xray.Core.v1");
        var snapshot = new XrayCoreEntity { Id = 1, Configuration = protector.Protect(original) };
        db.XrayCore.Add(snapshot);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var logger = NullLogger<NativeXrayStore>.Instance;
        var wrong = new EphemeralDataProtectionProvider();
        var refused = new NativeXrayStore(bench.Scopes, wrong, logger);
        await Assert.ThrowsAsync<XrayFailure>(() => refused.LoadAsync(ct)).ConfigureAwait(false);
        var retained = await db.XrayCore.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(snapshot.Configuration, retained.Configuration);
        var store = new NativeXrayStore(bench.Scopes, protection, logger);
        await store.LoadAsync(ct).ConfigureAwait(false);
        var restart = new NativeXrayStore(bench.Scopes, protection, logger);
        var restored = await restart.LoadAsync(ct).ConfigureAwait(false);
        var persisted = JsonSerializer.Serialize(restored);
        Assert.Equal(original, persisted);
        var current = await db.XrayCore.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Empty(current.Configuration);
        Assert.Equal(1, current.Revision);
        var settings = await db.XrayInboundSettings.SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(identity, settings.InterfaceId);
        Assert.DoesNotContain(fields.PrivateKey!, settings.Options, StringComparison.Ordinal);
        var hosts = await db.XrayVariants.SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(identity, hosts.InterfaceId);
        var grant = await db.XrayHostGrants.SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(clientId, grant.ClientId);
        Assert.Equal(hosts.Id, grant.HostId);
        var saved = await db.XrayConfigurations.AsNoTracking().Include(item => item.Client).SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(configurationId, saved.Id);
        Assert.Equal(account.Credential, saved.Client.Credential);
        Assert.Equal(account.SubscriptionId, saved.Client.SubscriptionId);
        await Assert.ThrowsAsync<XrayFailure>(() => refused.LoadAsync(ct)).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("vless", "tcp", "xtls-rprx-vision")]
    [InlineData("vless", "xhttp", "")]
    [InlineData("vmess", "tcp", "")]
    [InlineData("vmess", "xhttp", "")]
    [InlineData("trojan", "tcp", "")]
    [InlineData("trojan", "xhttp", "")]
    public void TheIssuedProfileCanBeUsedInAnOutboundChain(
        string protocol,
        string transport,
        string flow)
    {
        var fields = Fields() with { Protocol = protocol, Transport = transport, Flow = flow };
        var state = new NativeXrayState();
        var inbound = new NativeXrayInbound(3, "inbound", fields, true);
        var snapshot = NativeXrayInbounds.Snapshot(state, inbound);
        var credential = Guid.NewGuid();
        var link = XrayConfigLink.Build(snapshot, credential, "vpn.example.test", 8443, "Имя + #&");
        Assert.NotNull(link);
        var uri = XrayProfileLink.Address(link);
        Assert.NotNull(uri);
        Assert.Equal(protocol, uri.Scheme);
        var profile = XrayOutboundProfile.Read(link);
        Assert.NotNull(profile);
        Assert.Equal(transport, profile.Transport);
        var json = profile.Outbound.ToJsonString();
        Assert.DoesNotContain(fields.PrivateKey!, json, StringComparison.Ordinal);
        var key = credential.ToString("D");
        Assert.Contains(key, json, StringComparison.Ordinal);
        var hasPath = json.Contains("xhttpSettings", StringComparison.Ordinal);
        var http = transport == "xhttp";
        Assert.Equal(http, hasPath);
        if (protocol == "vmess")
        {
            var signed = XrayProfileLink.WithHello(link, "AAAA");
            Assert.NotNull(signed);
            var (original, ticket) = XrayHelloLinks.Split(signed);
            Assert.Equal(link, original);
            Assert.Equal("AAAA", ticket);
        }
    }

    private static XrayInterfaceFields Fields()
    {
        var variant = new XrayHostGroup("edge", [3], ["edge.example.test"], 443, false);
        var http = new { xPaddingBytes = "100-200" };
        var extra = JsonSerializer.SerializeToElement(http);
        var input = new XrayInterfaceFields("Test", "", 443, "", "/demo", "packet-up", "front.example.test:443",
            ["front.example.test"], ["01"], null, "vpn.example.test", null, extra, PublishedVariants: [variant]);
        return XrayInterfaceBuilder.WithGeneratedKey(input);
    }
}
