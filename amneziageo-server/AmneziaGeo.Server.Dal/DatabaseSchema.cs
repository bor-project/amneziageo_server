using AmneziaGeo.Server.Dal.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// Выбирает схему для установки и обновления базы сервера.
/// </summary>
public static class DatabaseSchema
{
    private const string AutomaticIpv6 = "20261126083234_AutomaticInterfaceIpv6";

    private enum State
    {
        Empty,
        Legacy,
        Current,
        Pending
    }

    internal static void UseLegacy(SqliteDbContextOptionsBuilder options)
    {
        options.MigrationsAssembly("AmneziaGeo.Server.Legacy");
    }

    /// <summary>
    /// Подготавливает рабочую базу и возвращает признак первой установки.
    /// </summary>
    public static async Task<bool> PrepareAsync(
        AppDbContext db,
        CancellationToken ct)
    {
        var database = db.Database;
        var connection = (SqliteConnection)database.GetDbConnection();
        await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var state = Inspect(db, connection);
            var created = false;
            if (state == State.Empty)
            {
                created = await CreateAsync(db, connection, ct).ConfigureAwait(false);
                state = Inspect(db, connection);
            }

            if (!created && state is (State.Legacy or State.Pending))
            {
                var backup = new DatabaseBackup(db);
                await backup.CopyAsync(ct).ConfigureAwait(false);
            }

            await ApplyAsync(db, connection, state, ct).ConfigureAwait(false);
            return created;
        }
        finally
        {
            await database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private static async Task<bool> CreateAsync(
        AppDbContext db,
        SqliteConnection connection,
        CancellationToken ct)
    {
        var migrator = db.GetService<IMigrator>();
        var script = migrator.GenerateScript(
            Migration.InitialDatabase, Initial.Id, MigrationsSqlGenerationOptions.NoTransactions);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' LIMIT 1";
        if (command.ExecuteScalar() is not null)
        {
            return false;
        }

        command.CommandText = script;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    internal static async Task UpgradeAsync(
        SqliteConnection connection,
        CancellationToken ct)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        options.UseSqlite(connection);
        using var db = new AppDbContext(options.Options);
        var state = Inspect(db, connection);
        if (state == State.Empty)
        {
            throw new InvalidDataException("The backup has no server schema.");
        }

        await ApplyAsync(db, connection, state, ct).ConfigureAwait(false);
        ValidateStructure(connection);
        await db.AloneAsync(() => RuleSources.MoveAsync(db, ct), ct).ConfigureAwait(false);
    }

    private static State Inspect(
        AppDbContext db,
        SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT name FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' AND type = 'table'
            """;
        var tables = new HashSet<string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }
        }

        if (tables.Count == 0)
        {
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*' LIMIT 1";
            if (command.ExecuteScalar() is null)
            {
                return State.Empty;
            }
        }

        if (!tables.Contains("__EFMigrationsHistory") || !tables.Contains("AspNetUsers"))
        {
            throw new InvalidDataException("Unknown server database.");
        }

        command.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
        var applied = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                applied.Add(reader.GetString(0));
            }
        }

        var history = Initial.History;
        var migrations = db.Database.GetMigrations().ToArray();
        if (migrations.Length == 0 || migrations[0] != Initial.Id)
        {
            throw new InvalidDataException("The server schema baseline is missing.");
        }

        var following = migrations.Skip(1);
        var released = history.Concat(following);
        var recorded = applied.Contains(AutomaticIpv6);
        command.CommandText = "SELECT 1 FROM pragma_table_info('Configs') WHERE name = 'Ipv6AutoAddress'";
        var hasAddress = command.ExecuteScalar() is not null;
        if (recorded != hasAddress)
        {
            throw new InvalidDataException("Inconsistent automatic IPv6 migration history.");
        }

        var development = !recorded && applied.Count > 0 && string.CompareOrdinal(applied[^1], AutomaticIpv6) > 0;
        var expected = development ? released.Where(id => id != AutomaticIpv6).ToArray() : released.ToArray();
        var prefix = expected.Take(applied.Count);
        if (applied.Count == 0 || applied.Count > expected.Length || !applied.SequenceEqual(prefix))
        {
            throw new InvalidDataException("Unknown, incomplete or newer server migration history.");
        }

        if (development || applied.Count < history.Count)
        {
            return State.Legacy;
        }

        if (!tables.Contains("Panel") || !tables.Contains("Configs"))
        {
            throw new InvalidDataException("Incomplete server database.");
        }

        return applied.Count == expected.Length ? State.Current : State.Pending;
    }

    private static async Task ApplyAsync(
        AppDbContext db,
        SqliteConnection connection,
        State state,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (state == State.Current)
        {
            return;
        }

        if (state == State.Empty)
        {
            throw new InvalidDataException("Server initialization did not complete.");
        }

        if (state == State.Legacy)
        {
            var options = new DbContextOptionsBuilder<AppDbContext>();
            options.UseSqlite(connection, UseLegacy);
            using var legacy = new AppDbContext(options.Options);
            var ids = legacy.Database.GetMigrations();
            if (!Initial.History.SequenceEqual(ids))
            {
                throw new InvalidDataException("Incompatible server migration library.");
            }

            await legacy.Database.MigrateAsync(ct).ConfigureAwait(false);
        }

        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        if (Inspect(db, connection) != State.Current)
        {
            throw new InvalidDataException("Server migration did not complete.");
        }
    }

    private static void ValidateStructure(SqliteConnection connection)
    {
        using var reference = new SqliteConnection("Data Source=:memory:");
        reference.Open();
        using var create = reference.CreateCommand();
        create.CommandText = Initial.Script;
        create.ExecuteNonQuery();
        var expected = Objects(reference);
        var actual = Objects(connection);
        if (!actual.IsSupersetOf(expected))
        {
            throw new InvalidDataException("The server backup is missing required schema objects.");
        }
    }

    private static HashSet<string> Objects(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT type || ':' || name FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT GLOB 'sqlite_*'
            UNION ALL
            SELECT 'column:' || s.name || '.' || c.name FROM sqlite_schema s JOIN pragma_table_xinfo(s.name) c
                WHERE s.type = 'table' AND s.name NOT GLOB 'sqlite_*'
            """;
        using var reader = command.ExecuteReader();
        var objects = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            objects.Add(reader.GetString(0));
        }

        return objects;
    }
}
