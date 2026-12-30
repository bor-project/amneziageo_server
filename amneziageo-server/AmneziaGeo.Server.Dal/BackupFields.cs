using System.Buffers.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Dal;

internal static class BackupFields
{
    internal delegate string Transfer(IDataProtector protector, string stored);

    private sealed record Field(
        string Table,
        string Column,
        string Purpose,
        Func<SqliteDataReader, string[]>? Scope = null,
        string Key = "rowid",
        bool Required = false,
        string? HashColumn = null);

    private const string Replica = "AmneziaGeo.Federation.Replica.v1";

    private static readonly Field[] Fields =
    [
        new("XrayCore", "Configuration", "AmneziaGeo.Xray.Core.v1"),
        new("XrayCore", "RoutingTemplate", "AmneziaGeo.Xray.Routing.v1"),
        new("XrayInterfaces", "PendingOperation", "AmneziaGeo.Xray.InterfaceOperation.v1"),
        new("XrayInboundSettings", "Options", "AmneziaGeo.Xray.Inbound.v1", row => [GuidText(row, "InterfaceId")], Required: true),
        new("XrayVariants", "Options", "AmneziaGeo.Xray.Variant.v1", row => [GuidText(row, "InterfaceId"), (string)row["Id"]], Required: true),
        new("XrayConfigurations", "Credential", "AmneziaGeo.Xray.ClientCredential.v1", row => [GuidText(row, "Id")], Required: true),
        new("XrayClients", "Credential", "AmneziaGeo.Xray.ClientCredential.v1", row => [GuidText(row, "Id")], Required: true),
        new("Outbounds", "XrayCredential", "AmneziaGeo.Xray.OutboundCredential.v1"),
        new("ProfileAdmissions", "ProtectedSecret", ProfileAdmissionEntity.Purpose, row => [GuidText(row, "Id")]),
        new("PersonalSubscriptions", "ProtectedToken", "AmneziaGeo.PersonalSubscription.v1", row => [GuidText(row, "Id", "D")], Required: true),
        new("FederationReplicas", "Body", Replica, ReplicaScope, Required: true),
        new("FederationPublicReplicas", "Body", Replica, ReplicaScope, Required: true),
        new("FederationPublicReplicas", "TransportProofs", Replica, ReplicaScope),
        new("FederationPublicationGrants", "PublicationId", Replica, row => ["publication:" + row["TokenHash"]], "TokenHash", Required: true),
        new("FederationPublicPublicationGrants", "PublicationId", Replica, row => ["public-publication:" + row["TokenHash"]], "TokenHash", Required: true),
        new("ClientUpdates", "ReleaseSyncJson", "AmneziaGeo.ReleaseSource.Token.v1"),
        new("PersonalDevices", "ProtectedToken", "AmneziaGeo.PersonalDevice.v1", DeviceScope, HashColumn: "TokenHash")
    ];

    internal static void Visit(
        SqliteConnection connection,
        IDataProtectionProvider provider,
        Transfer transfer,
        CancellationToken ct,
        SqliteTransaction? transaction = null)
    {
        foreach (var field in Fields)
        {
            ct.ThrowIfCancellationRequested();
            using var exists = connection.CreateCommand();
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM pragma_table_info($table) WHERE name IN ($column, $lookup)";
            var lookup = field.HashColumn ?? field.Column;
            exists.Parameters.AddWithValue("$table", field.Table);
            exists.Parameters.AddWithValue("$column", field.Column);
            exists.Parameters.AddWithValue("$lookup", lookup);
            var count = (long)exists.ExecuteScalar()!;
            if (count == 0)
            {
                continue;
            }

            if (field.HashColumn is not null && count != 2)
            {
                throw new InvalidDataException("A protected setting is missing its lookup column.");
            }

            var root = provider.CreateProtector(field.Purpose);
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            var condition = field.HashColumn is { } hash
                ? $"WHERE {field.Column} IS NOT NULL OR {hash} IS NOT NULL"
                : field.Required ? string.Empty : $"WHERE {field.Column} <> ''";
            query.CommandText = $"SELECT {field.Key}, * FROM {field.Table} {condition} ORDER BY {field.Key}";
            using var rows = query.ExecuteReader();
            while (rows.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (rows[field.Column] is not string stored)
                {
                    throw new InvalidDataException("A protected setting is missing.");
                }

                var scope = field.Scope?.Invoke(rows) ?? [];
                var protector = scope.Length > 0 ? root.CreateProtector(scope) : root;
                var value = field.Column == "ReleaseSyncJson"
                    ? UpdateTokens(stored, protector, transfer)
                    : transfer(protector, stored);
                if (field.HashColumn is { } paired)
                {
                    if (rows[paired] is not string expected)
                    {
                        throw new InvalidDataException("A token lookup is missing.");
                    }

                    var token = protector.Unprotect(value);
                    var fingerprint = RefreshTokenStore.Fingerprint(token);
                    var actual = Convert.ToHexStringLower(fingerprint);
                    if (actual != expected)
                    {
                        throw new InvalidDataException("A protected token does not match its lookup.");
                    }
                }

                if (transaction is null || value == stored)
                {
                    continue;
                }

                using var change = connection.CreateCommand();
                change.Transaction = transaction;
                change.CommandText = $"UPDATE {field.Table} SET {field.Column} = $value WHERE {field.Key} = $id";
                var id = rows.GetValue(0);
                change.Parameters.AddWithValue("$value", value);
                change.Parameters.AddWithValue("$id", id);
                if (change.ExecuteNonQuery() != 1)
                {
                    throw new InvalidDataException("A protected setting could not be restored.");
                }
            }
        }
    }

    private static string GuidText(
        SqliteDataReader row,
        string column,
        string format = "N")
    {
        var text = (string)row[column];
        var id = Guid.Parse(text);
        return id.ToString(format);
    }

    private static string[] DeviceScope(SqliteDataReader row)
    {
        var scope = GuidText(row, "Id", "D");
        return [scope];
    }

    private static string[] ReplicaScope(SqliteDataReader row)
    {
        var hash = (byte[])row["TokenHash"];
        return [Base64Url.EncodeToString(hash)];
    }

    private static string UpdateTokens(
        string stored,
        IDataProtector root,
        Transfer transfer)
    {
        var document = JsonNode.Parse(stored);
        if (document?["ProtectedTokens"] is null)
        {
            return stored;
        }

        var tokens = document["ProtectedTokens"]!.AsObject();
        var urls = tokens.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        foreach (var url in urls)
        {
            var protector = root.CreateProtector(url);
            var token = tokens[url]?.GetValue<string>() ?? throw new InvalidDataException("Missing release token.");
            tokens[url] = transfer(protector, token);
        }

        return document.ToJsonString();
    }
}
