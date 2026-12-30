using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Dal.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class DatabaseSchemaTests
{
    [Fact]
    public async Task InitialMigrationReproducesTheHistoricalSchemaAndRows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var baseline = OpenMemory();
        using var current = Context(baseline);
        using var reference = OpenMemory();
        using var model = Context(reference);
        using var legacy = LegacyDatabase.Open(model);
        var migrations = current.Database.GetMigrations().ToArray();
        Assert.Equal(Initial.Id, migrations[0]);
        var oldIds = legacy.Database.GetMigrations().ToArray();
        Assert.Equal(Initial.History, oldIds);
        var historical = legacy.GetService<IMigrator>();
        var fresh = current.GetService<IMigrator>();
        await historical.MigrateAsync(Initial.Id, ct).ConfigureAwait(false);
        await fresh.MigrateAsync(Initial.Id, ct).ConfigureAwait(false);
        await RuleSources.MoveAsync(legacy, ct).ConfigureAwait(false);
        var actual = Snapshot(baseline);
        var expected = Snapshot(reference);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ConcurrentInitializationCreatesJustOneBaseline()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var path = Path.Combine(folder.Path, "server.db");
        var settings = $"Data Source={path};Pooling=False";
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(_ => StartAsync()).ToArray();
        start.SetResult();
        var created = await Task.WhenAll(attempts).ConfigureAwait(false);
        var first = created.Where(value => value).ToArray();
        Assert.Single(first);
        var files = Directory.GetFiles(folder.Path, "backup-*.db");
        Assert.Empty(files);

        async Task<bool> StartAsync()
        {
            using var connection = new SqliteConnection(settings);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            using var db = Context(connection);
            await start.Task.ConfigureAwait(false);
            return await DatabaseSchema.PrepareAsync(db, ct).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData("20261219130000_LinkedUpdatesOnly", true)]
    [InlineData("20261230090000_ManualAssignments", false)]
    public async Task BothReleasedAndDevelopmentDatabasesKeepTheirInterfaces(
        string revision,
        bool automatic)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var draft = ConfigDefaults.Fresh("awg42") with { IsEnabled = false };
        var created = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var source = await LegacyDatabase.FromAsync(bench.Db, revision).ConfigureAwait(false);
        await using var release = source.ConfigureAwait(false);
        var connection = (SqliteConnection)source.Db.Database.GetDbConnection();
        if (automatic)
        {
            Execute(connection, "UPDATE Configs SET Ipv6AutoAddress = '2001:db8::42' WHERE Name = 'awg42'");
        }
        else
        {
            Execute(connection, """
                ALTER TABLE Configs DROP COLUMN Ipv6AutoAddress;
                DELETE FROM __EFMigrationsHistory WHERE MigrationId = '20261126083234_AutomaticInterfaceIpv6';
                """);
        }

        await DatabaseSchema.UpgradeAsync(connection, ct).ConfigureAwait(false);
        await DatabaseSchema.UpgradeAsync(connection, ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Ipv6AutoAddress FROM Configs WHERE Name = 'awg42'";
        var address = command.ExecuteScalar();
        var expected = automatic ? "2001:db8::42" : string.Empty;
        Assert.Equal(expected, address);
        command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '20261126083234_AutomaticInterfaceIpv6'";
        var count = command.ExecuteScalar();
        Assert.Equal(1L, count);
    }

    [Theory]
    [InlineData("20261124140354_PendingInterfaceChanges")]
    [InlineData("20261219130000_LinkedUpdatesOnly")]
    [InlineData("20261229130000_ClientSettings")]
    [InlineData("20261230090000_ManualAssignments")]
    public async Task ExistingDatabaseKeepsItsDataAndBackupAcrossRestarts(string previous)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var file = Path.Combine(folder.Path, "server.db");
        var settings = $"Data Source={file};Pooling=False";
        using var connection = new SqliteConnection(settings);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var current = Context(connection);
        using (var legacy = LegacyDatabase.Open(current))
        {
            var migrator = legacy.GetService<IMigrator>();
            await migrator.MigrateAsync(previous, ct).ConfigureAwait(false);
        }

        Execute(connection, RestorePreparationTests.AddRole);
        var created = await DatabaseSchema.PrepareAsync(current, ct).ConfigureAwait(false);
        Assert.False(created);
        var again = await DatabaseSchema.PrepareAsync(current, ct).ConfigureAwait(false);
        Assert.False(again);
        var files = Directory.GetFiles(folder.Path, "backup-*.db");
        var fileBefore = Assert.Single(files);
        var backup = $"Data Source={fileBefore};Mode=ReadOnly;Pooling=False";
        using var saved = new SqliteConnection(backup);
        saved.Open();
        var before = Last(saved);
        var after = Last(connection);
        var newest = DatabaseCheck.Newest();
        Assert.Equal(previous, before);
        Assert.Equal(newest, after);
        using var fresh = OpenMemory();
        using var direct = Context(fresh);
        var first = await DatabaseSchema.PrepareAsync(direct, ct).ConfigureAwait(false);
        Assert.True(first);
        await RuleSources.MoveAsync(current, ct).ConfigureAwait(false);
        var expected = Snapshot(fresh);
        var actual = Snapshot(connection);
        Assert.Equal(expected, actual);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Name FROM AspNetRoles WHERE Id = 42";
        var role = command.ExecuteScalar();
        Assert.Equal("backup", role);
    }

    [Theory]
    [InlineData("DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%_RoutingTable'")]
    [InlineData("INSERT INTO __EFMigrationsHistory VALUES ('99990101000001_New', '10.0.16')")]
    [InlineData("DROP TABLE __EFMigrationsHistory")]
    public async Task RefuseUnknownHistoryWithoutChangingTheDatabase(string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = OpenMemory();
        using var db = Context(connection);
        await DatabaseSchema.PrepareAsync(db, ct).ConfigureAwait(false);
        Execute(connection, sql);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT total_changes()";
        var before = command.ExecuteScalar();
        await Assert.ThrowsAsync<InvalidDataException>(() => DatabaseSchema.PrepareAsync(db, ct)).ConfigureAwait(false);
        var after = command.ExecuteScalar();
        Assert.Equal(before, after);
    }

    private static string Last(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT max(MigrationId) FROM __EFMigrationsHistory";
        return (string)command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static AppDbContext Context(SqliteConnection connection)
    {
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        builder.UseSqlite(connection);
        return new AppDbContext(builder.Options);
    }

    private static SqliteConnection OpenMemory()
    {
        var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        return connection;
    }

    private static List<string> Snapshot(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_key_check";
        var violation = command.ExecuteScalar();
        Assert.Null(violation);
        command.CommandText = "PRAGMA integrity_check";
        var integrity = command.ExecuteScalar();
        Assert.Equal("ok", integrity);
        var result = new List<string>();
        command.CommandText = """
            SELECT type || ' ' || name || ' ' || sql FROM sqlite_schema WHERE sql IS NOT NULL
              AND name NOT GLOB 'sqlite_*' AND name <> '__EFMigrationsLock' ORDER BY type, name;
            SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId;
            SELECT * FROM TrafficRules ORDER BY Id;
            SELECT * FROM RoutingEntries ORDER BY Id;
            SELECT * FROM RoutingEntryRules ORDER BY 1, 2;
            """;
        using var reader = command.ExecuteReader();
        do
        {
            while (reader.Read())
            {
                var fields = new object[reader.FieldCount];
                reader.GetValues(fields);
                var value = string.Join("|", fields);
                var normalized = value.ReplaceLineEndings("\n");
                result.Add(normalized);
            }
        }
        while (reader.NextResult());

        return result;
    }
}
