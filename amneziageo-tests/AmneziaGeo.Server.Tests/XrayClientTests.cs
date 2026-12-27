using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayClientTests
{
    [Fact]
    public async Task MigrationPreservesTheExistingConfigurationAndProtectedCredential()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var migration = db.GetService<IMigrator>();
        var id = Guid.NewGuid();
        var inbound = Guid.NewGuid();
        var row = new XrayInterfaceEntity { Id = inbound, PanelId = "test-panel", Tag = "test-inbound", Managed = true };

        await migration.MigrateAsync("20261227134000_XrayConfigurations", ct).ConfigureAwait(false);
        db.XrayInterfaces.Add(row);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var values = new object[] { id, inbound, "Client name", "stable-subscription", "protected-credential", true };
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO XrayConfigurations (Id, InterfaceId, Name, SubscriptionId, Credential, Ready) VALUES ({0}, {1}, {2}, {3}, {4}, {5})",
            values,
            ct).ConfigureAwait(false);
        await migration.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);

        var upgraded = await db.XrayConfigurations.Include(one => one.Client).SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(id, upgraded.Id);
        Assert.Equal(id, upgraded.ClientId);
        Assert.Equal(inbound, upgraded.InterfaceId);
        Assert.True(upgraded.Ready);
        Assert.Equal("test-panel", upgraded.Client.PanelId);
        Assert.Equal("ag-" + id.ToString("N"), upgraded.Client.ProviderEmail);
        Assert.Equal("Client name", upgraded.Client.Name);
        Assert.Equal("stable-subscription", upgraded.Client.SubscriptionId);
        Assert.Equal("protected-credential", upgraded.Client.Credential);

        await migration.MigrateAsync("20261227134000_XrayConfigurations", ct).ConfigureAwait(false);
        await migration.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var restored = await db.XrayConfigurations.Include(one => one.Client).SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(id, restored.Id);
        Assert.Equal(upgraded.Client.Credential, restored.Client.Credential);
    }

    [Fact]
    public void SharedTrafficIsReadOnceForAnAccountWithTwoInbounds()
    {
        var stats = JsonSerializer.SerializeToElement(new
        {
            clientStats = new[] { new { email = "client", enable = true, up = 10, down = 30 } }
        });
        var first = Snapshot(1, stats);
        var second = Snapshot(2, stats);

        var traffic = XrayClientState.Traffic([first, second], "client");
        Assert.NotNull(traffic);
        Assert.Equal(10, traffic.Upload);
        Assert.Equal(30, traffic.Download);
        Assert.Equal("active", XrayClientState.Status(new XrayClientPolicy(true, 0, 41, 0, ""), traffic, 50));
        Assert.Equal("spent", XrayClientState.Status(new XrayClientPolicy(true, 0, 40, 0, ""), traffic, 50));
        Assert.Equal("expired", XrayClientState.Status(new XrayClientPolicy(true, 50, 0, 0, ""), traffic, 50));
        Assert.Equal("disabled", XrayClientState.Status(new XrayClientPolicy(false, 0, 0, 0, ""), traffic, 50));
    }

    [Fact]
    public void HostsSupplyOrderedVariantsAndOverrideTransportPublicationFields()
    {
        var row = Snapshot(1, default);
        var credential = Guid.NewGuid();
        var binding = new XrayInterfaceEntity { PublishedHost = "primary.example.test", PublishedPort = 443 };
        var options = new XrayHostOptions("same", "edge.example.test", "front.example.test", "/edge", "firefox", "h2", false, false);
        var earlier = new XrayHostGroup("a", [1], ["edge1.example.test:9443"], 443, false, false, 1, "Edge", options);
        var later = new XrayHostGroup("b", [1], ["[2001:db8::2]:8443"], 443, false, false, 2);
        var disabled = new XrayHostGroup("c", [1], ["disabled.example.test"], 444, true);
        var hidden = new XrayHostGroup("d", [1], ["hidden.example.test"], 444, false, true);

        var subscription = XrayPublication.Build(binding, row, [later, disabled, hidden, earlier], "fallback.example.test", "Client", credential, true);
        var urls = subscription.Select(link => new Uri(link)).ToArray();
        Assert.Equal(["primary.example.test", "edge1.example.test", "[2001:db8::2]"], urls.Select(uri => uri.Host));
        Assert.Equal(9443, urls[1].Port);
        Assert.Equal(8443, urls[2].Port);
        Assert.Contains("sni=edge.example.test", urls[1].Query);
        Assert.Contains("host=front.example.test", urls[1].Query);
        Assert.Contains("path=%2Fedge", urls[1].Query, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fp=firefox", urls[1].Query);
        Assert.Contains("alpn=h2", urls[1].Query);
        Assert.All(urls, uri => Assert.Equal(credential.ToString("D"), uri.UserInfo));

        var direct = XrayPublication.Build(binding, row, [later, disabled, hidden, earlier], "fallback.example.test", "Client", credential, false);
        Assert.Contains(direct, link => new Uri(link).Host == "hidden.example.test");
    }

    private static XrayInterfaceSnapshot Snapshot(int id, JsonElement stats)
    {
        var inbound = new XrayInbound(id, "tag", "test", "vless", "", 443, true, true);
        var fields = new XrayInterfaceFields("test", "", 443, "", "/", "auto", "example.test:443", ["example.test"], ["01"], null, "", null);
        var key = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(new byte[32]);
        var stream = JsonSerializer.SerializeToElement(new { realitySettings = new { privateKey = key } });
        return new XrayInterfaceSnapshot(inbound, "revision", fields, true, true, 0, 0, stats, default, stream, default);
    }
}
