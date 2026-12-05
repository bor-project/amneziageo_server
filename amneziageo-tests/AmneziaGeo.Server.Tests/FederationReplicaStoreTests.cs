using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Tests;

public sealed class FederationReplicaStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 20, 1, 0, TimeSpan.Zero);

    private const string Address = "https://peer.example.net/";
    private const string PreviousMigration = "20261205200000_FederationExchange";
    private const string Send = """[{"role":"subscriptions","direction":"send"}]""";
    private const string Receive = """[{"role":"subscriptions","direction":"receive"}]""";
    private const string Both = """[{"role":"subscriptions","direction":"both"}]""";
    private const string Token = "source-subscription";

    [Fact]
    public async Task GrantsAreExplicitBoundToTheLinkAndRevokedBySourceRotation()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        var ct = TestContext.Current.CancellationToken;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        var store = new FederationStore(db);
        var sender = await AddPeerAsync(store, Send, "send", ct).ConfigureAwait(false);
        var receiver = await AddPeerAsync(store, Receive, "receive", ct).ConfigureAwait(false);
        var other = await AddPeerAsync(store, Both, "both", ct).ConfigureAwait(false);
        var config = new ConfigEntity { Name = "vpn" };
        db.Configs.Add(config);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var client = new ClientEntity { ConfigId = config.Id, Name = "test-client", SubscriptionId = Token, PublicKey = "public-key" };
        db.Clients.Add(client);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        Assert.Empty(await store.GetReplicaGrantsAsync(sender, "send", ct).ConfigureAwait(false));
        Assert.Null(await store.SetReplicaGrantsAsync(receiver, "receive", [client.Id], [], ct).ConfigureAwait(false));
        Assert.Null(await store.SetReplicaGrantsAsync(sender, "wrong", [client.Id], [], ct).ConfigureAwait(false));

        var created = Assert.Single((await store.SetReplicaGrantsAsync(sender, "send", [client.Id], [], ct).ConfigureAwait(false))!);
        var granted = Assert.Single(await store.GetReplicaGrantsAsync(sender, "send", ct).ConfigureAwait(false));
        Assert.Equal(client.Id, created.ClientId);
        Assert.Equal(43, created.Token.Length);
        Assert.NotEqual(Token, created.Token);
        Assert.Equal(RefreshTokenStore.Fingerprint(created.Token), granted.TokenHash);
        Assert.Empty((await store.SetReplicaGrantsAsync(sender, "send", [client.Id], [client.Id], ct).ConfigureAwait(false))!);
        Assert.Null(await store.SetReplicaGrantsAsync(sender, "send", [client.Id + 1], [client.Id], ct).ConfigureAwait(false));
        Assert.Empty(await store.GetReplicaGrantsAsync(other, "both", ct).ConfigureAwait(false));
        Assert.Equal(granted.TokenHash, Assert.Single(await store.GetReplicaGrantsAsync(sender, "send", ct).ConfigureAwait(false)).TokenHash);

        var distinct = Assert.Single((await store.SetReplicaGrantsAsync(other, "both", [client.Id], [], ct).ConfigureAwait(false))!);
        Assert.NotEqual(created.Token, distinct.Token);
        Assert.True(await store.RevokePeerAsync(other, ct).ConfigureAwait(false));
        var rePaired = new FederationCredentials("both-new", [4]);
        Assert.True(await store.AddPeerAsync(other, Address, Both, Now, ct, rePaired).ConfigureAwait(false));
        Assert.Empty(await store.GetReplicaGrantsAsync(other, rePaired.LinkId, ct).ConfigureAwait(false));

        await db.Clients.Where(row => row.Id == client.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.SubscriptionId, "changed"), ct).ConfigureAwait(false);
        await db.Clients.Where(row => row.Id == client.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.SubscriptionId, Token), ct).ConfigureAwait(false);
        Assert.Empty(await store.GetReplicaGrantsAsync(sender, "send", ct).ConfigureAwait(false));
        Assert.Null(await store.SetReplicaGrantsAsync(sender, "send", [client.Id], [client.Id], ct).ConfigureAwait(false));
        Assert.Empty(await store.GetReplicaGrantsAsync(sender, "send", ct).ConfigureAwait(false));
        var renewed = Assert.Single((await store.SetReplicaGrantsAsync(sender, "send", [client.Id], [], ct).ConfigureAwait(false))!);
        Assert.NotEqual(created.Token, renewed.Token);

        await db.Clients.Where(row => row.Id == client.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM FederationReplicaGrants").SingleAsync(ct)
            .ConfigureAwait(false));
    }

    [Fact]
    public async Task RevisionAndRoleGateWholeSnapshotsAcrossRePairAndMigration()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        var ct = TestContext.Current.CancellationToken;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var db = CreateContext(connection);
        var migrations = db.GetService<IMigrator>();
        await migrations.MigrateAsync(PreviousMigration, ct).ConfigureAwait(false);
        var peerId = Guid.NewGuid();
        var key = new byte[] { 1 };
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO FederationPeers (Id, HttpsAddress, RolesJson, PairedUtc, LinkId, PeerKey, ReceiveRevision)
            VALUES ({peerId}, {Address}, {Receive}, {Now.UtcDateTime}, 'original', {key}, 7)
            """, ct).ConfigureAwait(false);
        await migrations.MigrateAsync(cancellationToken: ct).ConfigureAwait(false);
        Assert.False(db.Database.HasPendingModelChanges());
        var store = new FederationStore(db);
        var sendPeer = await AddPeerAsync(store, Send, "outgoing", ct).ConfigureAwait(false);
        var other = await AddPeerAsync(store, Both, "other", ct).ConfigureAwait(false);
        var hash = RefreshTokenStore.Fingerprint("mirror");
        var first = new FederationReplica(hash, "encrypted-profile-a");
        var replacement = first with { Body = "encrypted-profile-b" };

        Assert.Equal(1, await store.ReserveReplicaRevisionAsync(peerId, "original", ct).ConfigureAwait(false));
        Assert.Equal(0, await store.ReserveReplicaRevisionAsync(peerId, "wrong", ct).ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(sendPeer, "outgoing", 1, Now, [first], ct).ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(peerId, "original", 1, Now, [first, replacement], ct).ConfigureAwait(false));
        Assert.True(await store.ReceiveReplicasAsync(peerId, "original", 1, Now, [first], ct).ConfigureAwait(false));
        Assert.Equal(first.Body, (await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false))?.Body);
        Assert.Null(await store.FindReplicaAsync(hash, Now.AddSeconds(1), ct).ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(peerId, "original", 1, Now, [], ct).ConfigureAwait(false));

        Assert.True(await store.ReceiveReplicasAsync(other, "other", 1, Now, [replacement], ct).ConfigureAwait(false));
        Assert.Null(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));
        Assert.True(await store.ReceiveReplicasAsync(other, "other", 2, Now, [], ct).ConfigureAwait(false));
        Assert.Equal(first.Body, (await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false))?.Body);

        Assert.True(await store.ReceiveReplicasAsync(peerId, "original", 2, Now.AddSeconds(1), [replacement], ct).ConfigureAwait(false));
        await store.ClearReplicasAsync(peerId, "original", Now, ct).ConfigureAwait(false);
        Assert.Equal(replacement.Body, (await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false))?.Body);
        await store.ClearReplicasAsync(peerId, "original", Now.AddSeconds(1), ct).ConfigureAwait(false);
        Assert.Null(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(peerId, "original", 2, Now, [first], ct).ConfigureAwait(false));

        Assert.True(await store.ReceiveReplicasAsync(peerId, "original", 3, Now, [first], ct).ConfigureAwait(false));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE FederationPeers SET RolesJson = {Send} WHERE Id = {peerId}", ct)
            .ConfigureAwait(false);
        Assert.Null(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE FederationPeers SET RolesJson = {Receive} WHERE Id = {peerId}", ct)
            .ConfigureAwait(false);
        Assert.True(await store.RevokePeerAsync(peerId, ct).ConfigureAwait(false));
        Assert.True(await store.AddPeerAsync(peerId, Address, Receive, Now, ct, new FederationCredentials("new-link", [2]))
            .ConfigureAwait(false));
        Assert.False(await store.ReceiveReplicasAsync(peerId, "original", 4, Now, [first], ct).ConfigureAwait(false));
        Assert.Null(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));
        Assert.True(await store.ReceiveReplicasAsync(peerId, "new-link", 1, Now, [replacement], ct).ConfigureAwait(false));
        await store.PruneReplicasAsync(Now.AddSeconds(1), ct).ConfigureAwait(false);
        Assert.Null(await store.FindReplicaAsync(hash, Now, ct).ConfigureAwait(false));

        await migrations.MigrateAsync(PreviousMigration, ct).ConfigureAwait(false);
        var migratedPeers = await db.Database.SqlQueryRaw<long>("SELECT COUNT(*) AS Value FROM FederationPeers").SingleAsync(ct)
            .ConfigureAwait(false);
        Assert.Equal(3, migratedPeers);
    }

    private static AppDbContext CreateContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);

    private static async Task<Guid> AddPeerAsync(FederationStore store, string roles, string linkId, CancellationToken ct)
    {
        var peer = Guid.NewGuid();
        Assert.True(await store.AddPeerAsync(peer, Address, roles, Now, ct, new FederationCredentials(linkId, [1]))
            .ConfigureAwait(false));
        return peer;
    }
}
