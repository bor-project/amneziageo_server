using System.Diagnostics;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Cli;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class DatabaseStartupTests
{
    [Theory]
    [InlineData("INSERT INTO __EFMigrationsHistory VALUES ('99990101000001_New', '10.0.16')")]
    [InlineData("DELETE FROM __EFMigrationsHistory WHERE MigrationId = '20260907081857_Configs'")]
    [InlineData("UPDATE __EFMigrationsHistory SET MigrationId = '20260907081857_Unknown' WHERE MigrationId = '20260907081857_Configs'")]
    [InlineData("DROP TABLE __EFMigrationsHistory")]
    [InlineData("ALTER TABLE Configs DROP COLUMN Ipv6AutoAddress")]
    public async Task IncompatibleHistoryStopsCommandsAndPanelBeforeChangingTheFile(string sql)
    {
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var database = Path.Combine(folder.Path, "server.db");
        var key = Path.Combine(folder.Path, "signing.key");
        await PrepareAsync(database, sql, ct).ConfigureAwait(false);
        var original = await File.ReadAllBytesAsync(database, ct).ConfigureAwait(false);

        await RefuseCommandAsync(database, key, ct).ConfigureAwait(false);
        var afterCommand = await File.ReadAllBytesAsync(database, ct).ConfigureAwait(false);
        Assert.Equal(original, afterCommand);

        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Configuration["Database:Path"] = database;
            builder.Configuration["Auth:SigningKeyPath"] = key;
            builder.Services.AddServerAuth(builder.Configuration);
            var app = builder.Build();
            await using var lifetime = app.ConfigureAwait(false);
            var migrated = app.TryMigrateDatabase();
            Assert.False(migrated);
        }
        finally
        {
            Pools.ClearUnder(folder.Path);
        }

        var afterPanel = await File.ReadAllBytesAsync(database, ct).ConfigureAwait(false);
        Assert.Equal(original, afterPanel);
        var backups = Directory.GetFiles(folder.Path, "backup-*.db");
        Assert.Empty(backups);
    }

    private static async Task PrepareAsync(
        string database,
        string sql,
        CancellationToken ct)
    {
        var settings = $"Data Source={database};Pooling=False";
        using var connection = new SqliteConnection(settings);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var builder = new DbContextOptionsBuilder<AppDbContext>();
        builder.UseSqlite(connection);
        using var db = new AppDbContext(builder.Options);
        await DatabaseSchema.PrepareAsync(db, ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var changed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        if (sql.StartsWith("DELETE", StringComparison.Ordinal) || sql.StartsWith("UPDATE", StringComparison.Ordinal))
        {
            Assert.Equal(1, changed);
        }
    }

    private static async Task RefuseCommandAsync(
        string database,
        string key,
        CancellationToken ct)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var assembly = typeof(DatabaseStartupTests).Assembly.Location;
        var runtime = Path.ChangeExtension(assembly, ".runtimeconfig.json");
        var dependencies = Path.ChangeExtension(assembly, ".deps.json");
        var cli = typeof(Context).Assembly.Location;
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "exec", "--runtimeconfig", runtime, "--depsfile", dependencies, cli, "role", "list", "--db", database }
        };
        start.Environment[ServerDatabase.PathVariable] = database;
        start.Environment[Context.KeyVariable] = key;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = TimeSpan.FromSeconds(30);
        timeout.CancelAfter(limit);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        var text = await output.ConfigureAwait(false);
        var reason = await error.ConfigureAwait(false);
        Assert.Equal(1, process.ExitCode);
        Assert.Empty(text);
        Assert.Contains("incompatible or incomplete", reason, StringComparison.Ordinal);
        Assert.Contains("verified backup", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", reason, StringComparison.Ordinal);
    }
}
