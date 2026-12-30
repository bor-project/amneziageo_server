using System.Text.Json;
using AmneziaGeo.Server.Api.Backup;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class RestorePreparationTests
{
    internal const string Previous = "20261219130000_LinkedUpdatesOnly";
    internal const string AddRole = """
        INSERT INTO AspNetRoles(Id, Title, IsBuiltin, CreatedUtc, Name)
        VALUES(42, 'Backup', 0, '2026-12-19 13:00:00+00:00', 'backup');
        """;

    internal static async Task CreatePreviousAsync(
        string file,
        CancellationToken ct)
    {
        var settings = $"Data Source={file};Pooling=False";
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        builder.UseSqlite(settings, DatabaseSchema.UseLegacy);
        using var db = new AppDbContext(builder.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous, ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task PortableUpgradeKeepsOldReleaseSettingsReadableWithTheReceivingServersKeys()
    {
        var url = "https://example.test/updates";
        var password = "temporary-test-password";
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var copy = folder.Write("upload.db", "");
        await CreatePreviousAsync(copy, ct).ConfigureAwait(false);
        var source = new EphemeralDataProtectionProvider();
        var target = new EphemeralDataProtectionProvider();
        var release = source.CreateProtector("AmneziaGeo.ReleaseSource.Token.v1", url);
        var token = release.Protect("test-value");
        var tokens = new Dictionary<string, string> { [url] = token };
        var settings = new { ProtectedTokens = tokens };
        var json = JsonSerializer.Serialize(settings);
        var connection = $"Data Source={copy};Pooling=False";
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        using (var db = new AppDbContext(options))
        {
            var update = new ClientUpdateEntity { Id = 1, ReleaseSyncJson = json };
            db.ClientUpdates.Add(update);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var exported = PortableBackup.Export(copy, password, source, ct);
        Assert.True(exported.IsSound, exported.Message);
        var prepared = await RestorePreparation.PrepareAsync(copy, target, password, ct).ConfigureAwait(false);
        Assert.True(prepared.IsSound, prepared.Message);
        var newest = DatabaseCheck.Newest();
        var version = Version(copy);
        Assert.Equal(newest, version);
        var verification = DatabaseCheck.JudgeRestore(copy, newest, source);
        Assert.Equal(PortableBackup.KeysUnavailable, verification.Code);
        using var restored = new AppDbContext(options);
        var entry = await restored.ClientUpdates.SingleAsync(ct).ConfigureAwait(false);
        using var document = JsonDocument.Parse(entry.ReleaseSyncJson!);
        var protectedToken = document.RootElement.GetProperty("ProtectedTokens").GetProperty(url).GetString()!;
        var receiver = target.CreateProtector("AmneziaGeo.ReleaseSource.Token.v1", url);
        var clear = receiver.Unprotect(protectedToken);
        Assert.Equal("test-value", clear);
    }

    [Fact]
    public async Task PanelUpgradesTheStagedDatabaseBeforeInstallation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var path = folder.Write("server.db", "live");
        var staged = DatabaseRestore.Staged(path);
        await CreatePreviousAsync(staged, ct).ConfigureAwait(false);
        Write(staged, AddRole);
        var previous = Version(staged);
        Assert.Equal(Previous, previous);

        var arguments = Array.Empty<string>();
        var builder = WebApplication.CreateSlimBuilder(arguments);
        builder.Configuration["Database:Path"] = path;
        await builder.RestoreDatabaseAsync(ct).ConfigureAwait(false);
        var newest = DatabaseCheck.Newest();
        var current = Version(path);
        Assert.Equal(newest, current);
        var available = DatabaseCheck.JudgeRestore(path, newest);
        Assert.True(available.IsSound, available.Message);
        var settings = $"Data Source={path};Mode=ReadOnly;Pooling=False";
        using var db = new SqliteConnection(settings);
        db.Open();
        using var query = db.CreateCommand();
        query.CommandText = "SELECT Id FROM AspNetRoles WHERE Name = 'backup'";
        var role = query.ExecuteScalar();
        Assert.Equal(42L, role);
        var backup = Path.Combine(folder.Path, "backup");
        var saved = Directory.GetFiles(backup, "server.db", SearchOption.AllDirectories);
        var original = Assert.Single(saved);
        var text = File.ReadAllText(original);
        Assert.Equal("live", text);
    }

    [Theory]
    [InlineData("UPDATE __EFMigrationsHistory SET MigrationId = '20261111000111_Unknown' WHERE MigrationId = (SELECT min(MigrationId) FROM __EFMigrationsHistory)")]
    [InlineData("INSERT INTO __EFMigrationsHistory VALUES ('99990101000000_Future', '20.0.0')")]
    [InlineData("DROP TABLE AspNetRoles")]
    [InlineData("CREATE TABLE XrayInterfaces(Id INT)")]
    [InlineData("PRAGMA foreign_keys = OFF; INSERT INTO AspNetUserRoles(UserId,RoleId) VALUES (9,10)")]
    public async Task PanelRejectsAnUnusableUpgradeWithoutTouchingTheLiveFiles(string damage)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var path = folder.Write("server.db", "live");
        var journal = folder.Write("server.db-wal", "live-journal");
        var staged = DatabaseRestore.Staged(path);
        await CreatePreviousAsync(staged, ct).ConfigureAwait(false);
        Write(staged, damage);
        var original = File.ReadAllBytes(staged);
        var arguments = Array.Empty<string>();
        var builder = WebApplication.CreateSlimBuilder(arguments);
        builder.Configuration["Database:Path"] = path;
        await builder.RestoreDatabaseAsync(ct).ConfigureAwait(false);

        var after = File.ReadAllText(path);
        var sidecar = File.ReadAllText(journal);
        Assert.Equal("live", after);
        Assert.Equal("live-journal", sidecar);
        var rejected = Directory.GetFiles(folder.Path, "restore.db.*.rejected");
        var copy = Assert.Single(rejected);
        var preserved = File.ReadAllBytes(copy);
        Assert.Equal(original, preserved);
        var leftovers = Directory.GetFiles(folder.Path, "backup-*");
        Assert.Empty(leftovers);
    }

    internal static string? Version(string file)
    {
        var settings = $"Data Source={file};Mode=ReadOnly;Pooling=False";
        using var connection = new SqliteConnection(settings);
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT max(MigrationId) FROM __EFMigrationsHistory";
        return query.ExecuteScalar() as string;
    }

    internal static void Write(string file, string sql)
    {
        var settings = $"Data Source={file};Mode=ReadWrite;Pooling=False";
        using var connection = new SqliteConnection(settings);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
