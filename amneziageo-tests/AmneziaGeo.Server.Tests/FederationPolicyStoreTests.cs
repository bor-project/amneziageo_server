using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Tests;

public sealed class FederationPolicyStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 18, 30, 0, TimeSpan.Zero);

    private const string Address = "https://peer.example.net/";
    private const string Link = "peer-link";
    private const string Mixed = """[{"role":"subscriptions","direction":"both"},{"role":"updates","direction":"receive"}]""";

    [Fact]
    public async Task SettingsApplyPerRoleWithoutWideningPairAndRejectStaleOperations()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        var ct = TestContext.Current.CancellationToken;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var peer = await AddPeerAsync(store, Mixed, ct).ConfigureAwait(false);
        var initial = (await store.FindExchangeAsync(peer, ct).ConfigureAwait(false))!.Policy;
        var subscription = initial.Roles.Single(role => role.Role == "subscriptions");
        var updates = initial.Roles.Single(role => role.Role == "updates");
        Assert.Equal(new FederationRolePolicy("subscriptions", true, true, true, true), subscription);
        Assert.Equal(new FederationRolePolicy("updates", false, true, false, false, false), updates);
        Assert.True(initial.AutomaticRefresh);
        Assert.Equal(peer, Assert.Single(await store.DueExchangesAsync(Now, 1, ct).ConfigureAwait(false)));
        Assert.False(await store.SetPeerPolicyAsync(peer, "old-link", initial, ct).ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, updates with { Own = true }] }, ct)
            .ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, updates with { SendCatalog = true }] }, ct)
            .ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription with { ReceiveReplicas = false }, updates] }, ct)
            .ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, subscription] }, ct).ConfigureAwait(false));

        subscription = subscription with { Own = true };
        Assert.True(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, updates] }, ct).ConfigureAwait(false));
        initial = (await store.FindExchangeAsync(peer, ct).ConfigureAwait(false))!.Policy;
        var hash = RefreshTokenStore.Fingerprint("incoming");
        var replica = new FederationReplica(hash, "encrypted-profile");
        var received = """[{"role":"subscriptions","available":true,"items":[]},{"role":"updates","available":true,"items":[]}]""";
        Assert.True(await store.ReceiveExchangeAsync(peer, Link, 1, received, Now, ct, initial.Revision).ConfigureAwait(false));
        Assert.True(await store.ReceiveReplicasAsync(peer, Link, 1, Now, [replica], ct, policyRevision: initial.Revision).ConfigureAwait(false));
        Assert.NotNull(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));

        var settings = initial with
        {
            AutomaticRefresh = false,
            Roles = [subscription with { ReceiveCatalog = false, ServeReplicas = false, Own = true }, updates],
        };
        Assert.True(await store.SetPeerPolicyAsync(peer, Link, settings, ct).ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, settings, ct).ConfigureAwait(false));
        Assert.Empty(await store.DueExchangesAsync(Now, 1, ct).ConfigureAwait(false));
        var state = (await store.FindExchangeAsync(peer, ct).ConfigureAwait(false))!;
        Assert.Equal(2, state.Policy.Revision);
        Assert.Equal("""[{"role":"updates","available":true,"items":[]}]""", state.ReceivedJson);
        Assert.Null(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));
        await store.ClearReplicasAsync(peer, Link, Now, ct, initial.Revision).ConfigureAwait(false);
        await store.RecordExchangeAttemptAsync(peer, Link, Now, "unauthorized", ct, initial.Revision).ConfigureAwait(false);
        Assert.Null((await store.FindExchangeAsync(peer, ct).ConfigureAwait(false))!.Error);
        Assert.Equal(1, await CountReplicasAsync(db, ct).ConfigureAwait(false));
        Assert.False(await store.ReceiveExchangeAsync(peer, Link, 2, received, Now, ct, initial.Revision).ConfigureAwait(false));
        Assert.Equal(0, await store.ReserveExchangeRevisionAsync(peer, Link, ct, initial.Revision).ConfigureAwait(false));
        Assert.Equal(0, await store.ReserveReplicaRevisionAsync(peer, Link, ct, initial.Revision).ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(peer, Link, 2, Now, [replica], ct, policyRevision: initial.Revision).ConfigureAwait(false));

        var deny = state.Policy with { Roles = [subscription with { ReceiveReplicas = false, ServeReplicas = false }, updates] };
        Assert.True(await store.SetPeerPolicyAsync(peer, Link, deny, ct).ConfigureAwait(false));
        Assert.Equal(0, await CountReplicasAsync(db, ct).ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(peer, Link, 2, Now, [replica], ct, policyRevision: 3).ConfigureAwait(false));
        Assert.Equal(0, await CountReplicasAsync(db, ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task LegacyVpnLinksCannotGrantAccessToProfiles()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        var ct = TestContext.Current.CancellationToken;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var peer = await AddPeerAsync(store, """[{"role":"amnezia","direction":"both"}]""", ct).ConfigureAwait(false);
        var policy = (await store.FindExchangeAsync(peer, ct).ConfigureAwait(false))!.Policy;
        var role = Assert.Single(policy.Roles);
        Assert.False(role.ReceiveReplicas);
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, policy with { Roles = [role with { Own = true }] }, ct)
            .ConfigureAwait(false));
        Assert.Null(await store.SetReplicaSelectionsAsync(peer, Link, [], [], [], [], ct, "amnezia", publicOnly: true)
            .ConfigureAwait(false));
    }

    [Fact]
    public async Task MigrationDistinguishesOwnershipFromLegacyTrustAndRevokesCopies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261212163000_FederationOwnership", ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var peer = await FederationLegacyData.PeerAsync(db, """[{"role":"subscriptions","direction":"both"},{"role":"configs","direction":"both"}]""", Link, ct)
            .ConfigureAwait(false);
        var old = """[{"role":"subscriptions","sendCatalog":true,"receiveCatalog":true,"receiveReplicas":true,"serveReplicas":true,"trusted":true,"allowRecovery":true}]""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE FederationPeers SET PolicyJson = {old}, ReceivedJson = '[]' WHERE Id = {peer};
            INSERT INTO FederationReplicas (PeerId, LinkId, Role, TokenHash, Body, ReceivedUtc, Extended)
            VALUES ({peer}, {Link}, 'subscriptions', randomblob(32), 'old', CURRENT_TIMESTAMP, 1);
            """, ct).ConfigureAwait(false);
        await migrator.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        await migrator.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var result = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
        Assert.Null(result!.ReceivedJson);
        var role = Assert.Single(result.Policy.Roles);
        Assert.True(role.ReceiveCatalog);
        Assert.False(role.Own);
        Assert.False(role.AllowRecovery);
        Assert.Equal(0, await CountReplicasAsync(db, ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task KeepsReplicaWithExplicitOwnershipOnRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261212163000_FederationOwnership", ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var peer = await FederationLegacyData.PeerAsync(db, """[{"role":"subscriptions","direction":"both"}]""", Link, ct).ConfigureAwait(false);
        var role = new FederationRolePolicy("subscriptions", true, true, true, true, Own: true);
        var policy = System.Text.Json.JsonSerializer.Serialize(new[] { role }, System.Text.Json.JsonSerializerOptions.Web);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE FederationPeers SET PolicyJson = {policy} WHERE Id = {peer}", ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO FederationReplicas (PeerId, LinkId, Role, TokenHash, Body, ReceivedUtc, Extended)
            VALUES ({peer}, {Link}, 'subscriptions', randomblob(32), 'current', CURRENT_TIMESTAMP, 1);
            """, ct).ConfigureAwait(false);

        await migrator.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        await migrator.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        db.ChangeTracker.Clear();
        var result = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
        Assert.True(Assert.Single(result!.Policy.Roles).Own);
        Assert.Equal(1, await CountReplicasAsync(db, ct).ConfigureAwait(false));
    }

    private static AppDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

    private static Task<long> CountReplicasAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM FederationReplicas").SingleAsync(ct);

    private static async Task<Guid> AddPeerAsync(FederationStore store, string roles, CancellationToken ct)
    {
        var peer = Guid.NewGuid();
        Assert.True(await store.AddPeerAsync(peer, Address, roles, Now, ct, new FederationCredentials(Link, [1]))
            .ConfigureAwait(false));
        return peer;
    }
}
