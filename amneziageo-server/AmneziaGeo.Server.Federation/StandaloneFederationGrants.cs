using System.Buffers.Text;
using System.Security.Cryptography;
using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record StandaloneFederationGrant(string TokenHash, string PublicationId);

internal sealed class StandaloneFederationGrants(StandaloneFederationOptions options, FederationReplicaProtection protection)
{
    internal async Task PrepareAsync(CancellationToken ct)
    {
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS FederationPublicationGrants (
                PeerId TEXT NOT NULL REFERENCES FederationPeers(Id) ON DELETE CASCADE,
                LinkId TEXT NOT NULL,
                SourceHash BLOB NOT NULL,
                TokenHash TEXT NOT NULL UNIQUE,
                PublicationId TEXT NOT NULL,
                PRIMARY KEY (PeerId, LinkId, SourceHash)
            ) WITHOUT ROWID;
            """;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal async Task<string?> MintAsync(Guid peerId, string linkId, string publicationId, CancellationToken ct)
    {
        var token = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var hash = Base64Url.EncodeToString(RefreshTokenStore.Fingerprint(token));
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO FederationPublicationGrants (PeerId, LinkId, SourceHash, TokenHash, PublicationId)
                SELECT $peer, $link, $source, $hash, $id
                WHERE EXISTS (
                    SELECT 1 FROM FederationPeers AS p, json_each(p.RolesJson) AS r
                    WHERE p.Id = $peer AND p.LinkId = $link AND p.PeerKey IS NOT NULL
                        AND json_extract(r.value, '$.role') = $role
                        AND json_extract(r.value, '$.direction') IN ('send', 'both')
                        AND EXISTS (
                            SELECT 1 FROM json_each(p.PolicyJson) AS policy
                            WHERE json_extract(policy.value, '$.role') = $role
                                AND json_extract(policy.value, '$.trusted') = 1))
                    AND (SELECT COUNT(*) FROM FederationPublicationGrants WHERE PeerId = $peer AND LinkId = $link) < $limit
                ON CONFLICT(PeerId, LinkId, SourceHash) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$peer", peerId);
        command.Parameters.AddWithValue("$link", linkId);
        command.Parameters.AddWithValue("$source", RefreshTokenStore.Fingerprint(publicationId));
        command.Parameters.AddWithValue("$hash", hash);
        command.Parameters.AddWithValue("$id", protection.Protect(Purpose(hash), publicationId));
        command.Parameters.AddWithValue("$role", options.Role);
        command.Parameters.AddWithValue("$limit", FederationStore.MaxReplicaGrants);
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1 ? token : null;
    }

    internal async Task<bool> RevokeAsync(Guid peerId, string linkId, string publicationId, CancellationToken ct)
    {
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM FederationPublicationGrants
            WHERE PeerId = $peer AND LinkId = $link AND SourceHash = $source;
            """;
        command.Parameters.AddWithValue("$peer", peerId);
        command.Parameters.AddWithValue("$link", linkId);
        command.Parameters.AddWithValue("$source", RefreshTokenStore.Fingerprint(publicationId));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    internal async Task<StandaloneFederationGrant[]> ReadAsync(Guid peerId, string linkId, CancellationToken ct)
    {
        using var connection = Connection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TokenHash, PublicationId FROM FederationPublicationGrants
            WHERE PeerId = $peer AND LinkId = $link ORDER BY SourceHash;
            """;
        command.Parameters.AddWithValue("$peer", peerId);
        command.Parameters.AddWithValue("$link", linkId);
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var grants = new List<StandaloneFederationGrant>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var hash = reader.GetString(0);
            var id = protection.Read(Purpose(hash), reader.GetString(1))
                ?? throw new InvalidDataException("A federated publication grant cannot be read.");
            grants.Add(new StandaloneFederationGrant(hash, id));
        }

        return [.. grants];
    }

    private SqliteConnection Connection() => new(options.ConnectionString);

    private static string Purpose(string tokenHash) => "publication:" + tokenHash;
}
