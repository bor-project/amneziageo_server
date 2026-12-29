using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Tests;

internal static class FederationLegacyData
{
    internal static async Task<ClientEntity[]> ClientsAsync(
        AppDbContext db,
        int count,
        string subscription,
        CancellationToken ct)
    {
        var config = new ConfigEntity { Name = "vpn" };
        db.Configs.Add(config);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var clients = new List<ClientEntity>();
        var now = DateTimeOffset.UtcNow;
        for (var number = 1; number <= count; number++)
        {
            var name = $"profile-{number}";
            var key = $"public-key-{number}";
            var insert = (FormattableString)$"""
                INSERT INTO Clients (Id, Address, ConfigId, CreatedUtc, DailyLimit, Dns, DnsMode, Inbound, IsEnabled,
                    Name, Note, PresharedKey, PrivateKey, PublicKey, SubscriptionId, UpdatedUtc, DisconnectRefused,
                    ResolverHanded, TrafficResetRx, TrafficResetTx)
                VALUES ({number}, '', {config.Id}, {now}, 0, '', 0, 0, 1, {name}, '', '', '', {key}, {subscription},
                    {now}, 0, 0, '0', '0')
                """;
            await db.Database.ExecuteSqlInterpolatedAsync(insert, ct).ConfigureAwait(false);
            var row = new ClientEntity { Id = number, ConfigId = config.Id, Name = name, PublicKey = key, SubscriptionId = subscription };
            clients.Add(row);
        }

        return clients.ToArray();
    }

    internal static async Task<Guid> PeerAsync(AppDbContext db, string roles, string link, CancellationToken ct)
    {
        var peer = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO FederationPeers (Id, HttpsAddress, RolesJson, PairedUtc, LinkId, PeerKey)
            VALUES ({peer}, 'https://peer.example.net/', {roles}, CURRENT_TIMESTAMP, {link}, X'01')
            """, ct).ConfigureAwait(false);
        return peer;
    }
}
