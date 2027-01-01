using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class ProxyProvisioningMigrationTests
{
    [Fact]
    public async Task EarlierManualAndImportedDestinationsRetainTheirAccessAfterUpgrade()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync().ConfigureAwait(false);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        using var db = new AppDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20270101180000_ProxyUdpTargetGrants").ConfigureAwait(false);

        var manual = """
            {"restricted":true,"destinations":[{"host":"vpn.example","port":51820}]}
            """;
        var peer = Guid.NewGuid();
        var ct = CancellationToken.None;
        var addProxy = (FormattableString)$"""
            INSERT INTO TransportProxies (
                Id, Name, Transport, Host, Port, Path, TargetsJson, AllowAnonymous, IsEnabled, Opened, ListenPort,
                OriginHttp, ProtocolVersion, Certificate, CertificateKey, Pin, Secret, ServerName, UpdatedUtc)
            VALUES (1, 'relay', 'websocket', 'relay.example', 443, 'relay', {manual}, 1, 1, 0, 0, 0, 0, '', '', '', '', '', '2027-01-01')
            """;
        var addPeer = (FormattableString)$"""
            INSERT INTO FederationPeers (Id, HttpsAddress, RolesJson, PairedUtc, LinkId, PeerKey)
            VALUES ({peer}, 'https://other.example/', '[]', '2027-01-01', 'link', X'01')
            """;
        var importLegacy = (FormattableString)$"""
            INSERT INTO ProxyUdpTargetGrants (ProxyKey, ProxyId, PeerId, LinkId, Host, Port)
            VALUES ('', 1, {peer}, 'link', 'vpn.example', 51821)
            """;
        await db.Database.ExecuteSqlInterpolatedAsync(addProxy, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(addPeer, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(importLegacy, ct).ConfigureAwait(false);
        await migrator.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        Assert.False(db.Database.HasPendingModelChanges());

        var store = new TransportProxyStore(db);
        var held = (await store.FindAsync(1, ct).ConfigureAwait(false))!;
        var unusedRequest = Guid.NewGuid();
        Assert.Null(await store.FindCreatedAsync(unusedRequest, ct).ConfigureAwait(false));
        Assert.Equal(manual, held.TargetsJson);
        var active = await store.TargetsAsync(held, ct).ConfigureAwait(false);
        Assert.True(ProxyTargetRules.AllowsAnonymous(active, "vpn.example", 51820, held.AllowAnonymous));
        Assert.True(ProxyTargetRules.AllowsAnonymous(active, "vpn.example", 51821, held.AllowAnonymous));

        var added = new ProxyDestination("vpn.example", 51822);
        var addedGrant = await store.AddUdpTargetGrantAsync(held.Id, peer, "link", [added], ct).ConfigureAwait(false);
        Assert.Null(addedGrant);
        active = await store.TargetsAsync(held, ct).ConfigureAwait(false);
        Assert.True(ProxyTargetRules.Allows(active, added.Host, added.Port));
        Assert.False(ProxyTargetRules.AllowsAnonymous(active, added.Host, added.Port, held.AllowAnonymous));

        var request = new ProxyRequest(held.Name, held.Transport, held.Host, held.Port, held.Path, held.IsEnabled,
            Targets: new ProxyTargets(true, [new("vpn.example", 51820), new("vpn.example", 51823)]));
        var draft = request.Draft(held);
        var updated = await store.SaveAsync(held.Id, draft, ct).ConfigureAwait(false);
        var policy = await store.TargetsAsync(updated, ct).ConfigureAwait(false);
        Assert.True(ProxyTargetRules.AllowsAnonymous(policy, "vpn.example", 51820, updated.AllowAnonymous));
        Assert.True(ProxyTargetRules.AllowsAnonymous(policy, "vpn.example", 51821, updated.AllowAnonymous));
        Assert.False(ProxyTargetRules.AllowsAnonymous(policy, "vpn.example", 51822, updated.AllowAnonymous));
        Assert.False(ProxyTargetRules.AllowsAnonymous(policy, "vpn.example", 51823, updated.AllowAnonymous));
    }
}
