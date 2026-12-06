using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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
        Assert.Equal(new FederationRolePolicy("subscriptions", true, true, false, true, true), subscription);
        Assert.Equal(new FederationRolePolicy("updates", false, true, false, false, false), updates);
        Assert.True(initial.AutomaticRefresh);
        Assert.Equal(peer, Assert.Single(await store.DueExchangesAsync(Now, 1, ct).ConfigureAwait(false)));
        Assert.False(await store.SetPeerPolicyAsync(peer, "old-link", initial, ct).ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, updates with { Trusted = true }] }, ct)
            .ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, updates with { SendCatalog = true }] }, ct)
            .ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription with { ReceiveReplicas = false }, updates] }, ct)
            .ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, initial with { Roles = [subscription, subscription] }, ct).ConfigureAwait(false));

        var hash = RefreshTokenStore.Fingerprint("incoming");
        var replica = new FederationReplica(hash, "encrypted-profile");
        var received = """[{"role":"subscriptions","available":true,"items":[]},{"role":"updates","available":true,"items":[]}]""";
        Assert.True(await store.ReceiveExchangeAsync(peer, Link, 1, received, Now, ct, initial.Revision).ConfigureAwait(false));
        Assert.True(await store.ReceiveReplicasAsync(peer, Link, 1, Now, [replica], ct, policyRevision: initial.Revision).ConfigureAwait(false));
        Assert.NotNull(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));

        var settings = initial with
        {
            AutomaticRefresh = false,
            Roles = [subscription with { ReceiveCatalog = false, ServeReplicas = false, Trusted = true }, updates],
        };
        Assert.True(await store.SetPeerPolicyAsync(peer, Link, settings, ct).ConfigureAwait(false));
        Assert.False(await store.SetPeerPolicyAsync(peer, Link, settings, ct).ConfigureAwait(false));
        Assert.Empty(await store.DueExchangesAsync(Now, 1, ct).ConfigureAwait(false));
        var state = (await store.FindExchangeAsync(peer, ct).ConfigureAwait(false))!;
        Assert.Equal(1, state.Policy.Revision);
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
        Assert.True(await store.ReceiveReplicasAsync(peer, Link, 2, Now, [replica], ct, policyRevision: 2).ConfigureAwait(false));
        Assert.Equal(0, await CountReplicasAsync(db, ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task StandaloneUpgradeRetainsOnlyExplicitGrantAndWithdrawalRetiresItsToken()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        var ct = TestContext.Current.CancellationToken;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var granted = await AddPeerAsync(store, Mixed, ct).ConfigureAwait(false);
        var other = await AddPeerAsync(store, Mixed, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE FederationPublicationGrants (
                PeerId TEXT NOT NULL REFERENCES FederationPeers(Id) ON DELETE CASCADE,
                LinkId TEXT NOT NULL,
                SourceHash BLOB NOT NULL,
                TokenHash TEXT NOT NULL UNIQUE,
                PublicationId TEXT NOT NULL,
                PRIMARY KEY (PeerId, LinkId, SourceHash)
            ) WITHOUT ROWID;
            """, ct).ConfigureAwait(false);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO FederationPublicationGrants (PeerId, LinkId, SourceHash, TokenHash, PublicationId)
            VALUES ({granted}, {Link}, X'00', 'fingerprint', 'encrypted-identifier'),
                ({other}, 'obsolete-link', X'01', 'obsolete-fingerprint', 'encrypted-identifier')
            """, ct).ConfigureAwait(false);

        await store.PreserveStandaloneTrustAsync("configs", ct).ConfigureAwait(false);
        var initial = (await store.FindExchangeAsync(granted, ct).ConfigureAwait(false))!.Policy;
        Assert.All(initial.Roles, role => Assert.False(role.Trusted));
        await store.PreserveStandaloneTrustAsync("subscriptions", ct).ConfigureAwait(false);
        var current = (await store.FindExchangeAsync(granted, ct).ConfigureAwait(false))!.Policy;
        Assert.Equal("subscriptions", Assert.Single(current.Roles.Where(role => role.Trusted)).Role);
        Assert.All((await store.FindExchangeAsync(other, ct).ConfigureAwait(false))!.Policy.Roles, role => Assert.False(role.Trusted));

        Assert.True(await store.SetPeerPolicyAsync(granted, Link, initial, ct).ConfigureAwait(false));
        await store.PreserveStandaloneTrustAsync("subscriptions", ct).ConfigureAwait(false);
        Assert.Equal(0, await db.Database.SqlQuery<long>(
            $"SELECT COUNT(*) AS Value FROM FederationPublicationGrants WHERE PeerId = {granted}")
            .SingleAsync(ct).ConfigureAwait(false));
        var retained = (await store.FindExchangeAsync(granted, ct).ConfigureAwait(false))!.Policy;
        Assert.All(retained.Roles, role => Assert.False(role.Trusted));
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
