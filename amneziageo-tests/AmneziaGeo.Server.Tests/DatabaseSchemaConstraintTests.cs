using AmneziaGeo.Server.Api.Backup;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class DatabaseSchemaConstraintTests
{
    private const string NonUnique = """
        DROP INDEX IX_Traffic_ClientId_Day;
        CREATE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day);
        """;

    [Theory]
    [InlineData("")]
    [InlineData("CREATE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day)")]
    [InlineData("CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(Day, ClientId)")]
    [InlineData("CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day, Rx)")]
    [InlineData("CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day) WHERE Rx > 0")]
    [InlineData("CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day COLLATE NOCASE)")]
    [InlineData("CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day DESC)")]
    [InlineData("CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, lower(Day))")]
    public async Task RefuseAnIncompatibleIndexEvenWithoutDuplicates(string replacement)
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = Context(connection);
        await DatabaseSchema.PrepareAsync(db, ct).ConfigureAwait(false);
        using var damage = connection.CreateCommand();
        damage.CommandText = "DROP INDEX IX_Traffic_ClientId_Day; " + replacement;
        damage.ExecuteNonQuery();

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => DatabaseSchema.PrepareAsync(db, ct)).ConfigureAwait(false);
        Assert.Contains("IX_Traffic_ClientId_Day", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidDataException>(
            () => DatabaseSchema.UpgradeAsync(connection, ct)).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("INTEGER", "CASCADE")]
    [InlineData("INTEGER NOT NULL", "RESTRICT")]
    public async Task RefuseIncompatibleColumnsAndRelationsDespiteTheCorrectIndex(
        string clientType,
        string onDelete)
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = Context(connection);
        await DatabaseSchema.PrepareAsync(db, ct).ConfigureAwait(false);
        using var damage = connection.CreateCommand();
        damage.CommandText = $"""
            DROP TABLE Traffic;
            CREATE TABLE Traffic(
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT, ClientId {clientType}, Day TEXT NOT NULL,
                Rx INTEGER NOT NULL, Tx INTEGER NOT NULL, SeenRx INTEGER NOT NULL, SeenTx INTEGER NOT NULL,
                FOREIGN KEY(ClientId) REFERENCES Clients(Id) ON DELETE {onDelete});
            CREATE UNIQUE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day);
            """;
        damage.ExecuteNonQuery();

        await Assert.ThrowsAsync<InvalidDataException>(
            () => DatabaseSchema.PrepareAsync(db, ct)).ConfigureAwait(false);
    }

    [Fact]
    public async Task DamagedTrafficStopsTheUpgradeBeforeTheFirstMigration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var file = folder.Write("server.db", "");
        await RestorePreparationTests.CreatePreviousAsync(file, ct).ConfigureAwait(false);
        RestorePreparationTests.Write(file, NonUnique);
        var original = File.ReadAllBytes(file);
        var settings = $"Data Source={file};Pooling=False";
        using (var connection = new SqliteConnection(settings))
        {
            using var db = Context(connection);
            await Assert.ThrowsAsync<InvalidDataException>(
                () => DatabaseSchema.PrepareAsync(db, ct)).ConfigureAwait(false);
        }

        var after = File.ReadAllBytes(file);
        Assert.Equal(original, after);
        var copies = Directory.GetFiles(folder.Path, "backup-*.db");
        Assert.Empty(copies);
    }

    [Fact]
    public async Task OpeningAndPanelRestoreRejectDuplicateDaysWithoutReplacingTheLiveFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var file = folder.Write("server.db", "live");
        var journal = folder.Write("server.db-wal", "live-journal");
        var staged = DatabaseRestore.Staged(file);
        await DuplicateDaysAsync(staged, ct).ConfigureAwait(false);
        var original = File.ReadAllBytes(staged);
        var settings = $"Data Source={staged};Pooling=False";
        using (var connection = new SqliteConnection(settings))
        {
            using var db = Context(connection);
            await Assert.ThrowsAsync<InvalidDataException>(
                () => DatabaseSchema.PrepareAsync(db, ct)).ConfigureAwait(false);
        }

        var unchanged = File.ReadAllBytes(staged);
        Assert.Equal(original, unchanged);
        var arguments = Array.Empty<string>();
        var builder = WebApplication.CreateSlimBuilder(arguments);
        builder.Configuration["Database:Path"] = file;
        await builder.RestoreDatabaseAsync(ct).ConfigureAwait(false);

        var live = File.ReadAllText(file);
        var sidecar = File.ReadAllText(journal);
        var rejected = Directory.GetFiles(folder.Path, "restore.db.*.rejected");
        var copy = Assert.Single(rejected);
        var preserved = File.ReadAllBytes(copy);
        Assert.Equal("live", live);
        Assert.Equal("live-journal", sidecar);
        Assert.Equal(original, preserved);
    }

    [Fact]
    public async Task MenuAndCliRefuseDuplicateDaysBeforeStoppingThePanel()
    {
        var linux = OperatingSystem.IsLinux();
        Skip.IfNot(linux);
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var backup = Path.Combine(folder.Path, "input.db");
        var file = folder.Write("server.db", "live");
        await DuplicateDaysAsync(backup, ct).ConfigureAwait(false);
        var source = File.ReadAllBytes(backup);
        var cli = Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.Server.Cli.dll");
        var command = $$"""
            export AMNEZIAGEO_DB='{{file}}'
            kind() { printf package; }
            data_dir() { printf '%s' '{{folder.Path}}'; }
            cli() { if [ "$1" = backup ]; then dotnet '{{cli}}' "$@"; fi; }
            panel_state() { printf running; }
            stop_panel() { echo panel-stop-called; }
            start_panel() { echo panel-start-called; }
            fit_host() { :; }
            show_address() { :; }
            restore_copy '{{backup}}'
            """;
        var result = await MenuQuestionsTests.RunAsync(command, "").ConfigureAwait(false);
        Assert.Equal(1, result.Exit);
        Assert.DoesNotContain("panel-stop-called", result.Told, StringComparison.Ordinal);
        Assert.DoesNotContain("panel-start-called", result.Told, StringComparison.Ordinal);
        var untouched = File.ReadAllBytes(backup);
        var live = File.ReadAllText(file);
        var leftovers = Directory.GetFiles(folder.Path, ".amneziageo-restore.*");
        Assert.Equal(source, untouched);
        Assert.Equal("live", live);
        Assert.Empty(leftovers);
    }

    private static AppDbContext Context(SqliteConnection connection)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        options.UseSqlite(connection);
        return new AppDbContext(options.Options);
    }

    private static async Task DuplicateDaysAsync(
        string file,
        CancellationToken ct)
    {
        using var bench = new Bench();
        var draft = ConfigDefaults.Fresh("awg42") with { Address = ["10.8.0.1/24"] };
        var endpoint = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(endpoint.IsOk, endpoint.Message);
        var client = ClientDefaults.Fresh(endpoint.Record!.Id, "sample") with { Address = ["10.8.0.2/32"] };
        var added = await bench.Clients.AddAsync(client, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);

        var settings = $"Data Source={file};Pooling=False";
        using var destination = new SqliteConnection(settings);
        destination.Open();
        var database = bench.Db.Database;
        await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            var source = (SqliteConnection)database.GetDbConnection();
            source.BackupDatabase(destination);
        }
        finally
        {
            await database.CloseConnectionAsync().ConfigureAwait(false);
        }

        using var query = destination.CreateCommand();
        query.CommandText = "PRAGMA journal_mode = DELETE;";
        query.ExecuteNonQuery();
        query.CommandText = NonUnique + """
            INSERT INTO Traffic(ClientId,Day,Rx,Tx,SeenRx,SeenTx)
            VALUES ($client,'2026-10-10',100,200,500,700), ($client,'2026-10-10',300,200,500,700);
            """;
        query.Parameters.AddWithValue("$client", added.Record!.Id);
        query.ExecuteNonQuery();
        query.CommandText = "SELECT COUNT(*) FROM Traffic WHERE ClientId = $client AND Day = '2026-10-10'";
        var rows = query.ExecuteScalar();
        Assert.Equal(2L, rows);
        query.Parameters.Clear();
        query.CommandText = "PRAGMA integrity_check";
        var integrity = query.ExecuteScalar();
        Assert.Equal("ok", integrity);
        query.CommandText = "PRAGMA foreign_key_check";
        var violation = query.ExecuteScalar();
        Assert.Null(violation);
    }
}
