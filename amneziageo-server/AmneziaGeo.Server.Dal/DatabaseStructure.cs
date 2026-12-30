using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// Сверяет ограничения базы с текущей схемой сервера.
/// </summary>
internal static class DatabaseStructure
{
    private static readonly Lazy<HashSet<Definition>> Required = new(Reference);

    private readonly record struct Definition(string Table, string Kind, string Name, string Details);

    internal static void Validate(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table = "")
    {
        var required = Required.Value;
        var actual = Read(connection, transaction, table);
        foreach (var item in required)
        {
            if (table.Length > 0 && table != item.Table)
            {
                continue;
            }

            if (!actual.Contains(item))
            {
                var message = $"Missing or incompatible server {item.Kind}: {item.Table}.{item.Name}.";
                throw new InvalidDataException(message);
            }
        }
    }

    private static HashSet<Definition> Reference()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>();
        options.UseSqlite(connection);
        using var db = new AppDbContext(options.Options);
        var migrator = db.GetService<IMigrator>();
        using var create = connection.CreateCommand();
        create.CommandText = migrator.GenerateScript(
            Migration.InitialDatabase, null, MigrationsSqlGenerationOptions.NoTransactions);
        create.ExecuteNonQuery();
        return Read(connection, null, "");
    }

    private static HashSet<Definition> Read(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$table", table);
        command.CommandText = """
            WITH targets AS (
                SELECT name FROM main.sqlite_schema
                WHERE type = 'table' AND name NOT GLOB 'sqlite_*' AND ($table = '' OR name = $table)
            )
            SELECT t.name, 'column', c.name,
                json_array(c.type, c."notnull", c.dflt_value, c.pk, c.hidden)
            FROM targets t CROSS JOIN pragma_table_xinfo(t.name, 'main') c
            UNION ALL
            SELECT t.name, 'index', CASE WHEN i.origin = 'c' THEN i.name ELSE i.origin END,
                json_array(i.origin, i."unique", i.partial,
                    json_group_array(json_array(k.name, k."desc", k.coll) ORDER BY k.seqno),
                    CASE WHEN i.partial = 1 OR min(k.cid) = -2 THEN replace(s.sql, char(13), '') END)
            FROM targets t
            CROSS JOIN pragma_index_list(t.name, 'main') i
            CROSS JOIN pragma_index_xinfo(i.name, 'main') k
            LEFT JOIN main.sqlite_schema s ON s.type = 'index' AND s.name = i.name
            WHERE k."key" = 1
            GROUP BY t.name, i.name
            UNION ALL
            SELECT t.name, 'foreign key', f."table",
                json_array(f.on_update, f.on_delete, f."match",
                    json_group_array(json_array(f."from", f."to") ORDER BY f.seq))
            FROM targets t CROSS JOIN pragma_foreign_key_list(t.name, 'main') f
            GROUP BY t.name, f.id
            UNION ALL
            SELECT tbl_name, type, name, replace(sql, char(13), '')
            FROM main.sqlite_schema
            WHERE type IN ('trigger', 'view') AND ($table = '' OR tbl_name = $table)
            """;
        using var reader = command.ExecuteReader();
        var definitions = new HashSet<Definition>();
        while (reader.Read())
        {
            var owner = reader.GetString(0);
            var kind = reader.GetString(1);
            var name = reader.GetString(2);
            var details = reader.GetString(3);
            var definition = new Definition(owner, kind, name, details);
            definitions.Add(definition);
        }

        return definitions;
    }
}
