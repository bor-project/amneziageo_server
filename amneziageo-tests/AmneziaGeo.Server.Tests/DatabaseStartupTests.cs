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

    [Theory]
    [InlineData("Configs", "history")]
    [InlineData("Configs", "index")]
    [InlineData("Configs", "file")]
    [InlineData("Configs", "directory")]
    [InlineData("Subscriptions", "history")]
    [InlineData("Subscriptions", "index")]
    [InlineData("Subscriptions", "file")]
    [InlineData("Subscriptions", "directory")]
    public async Task StandaloneHostsRejectInvalidExchangeBeforeServingOrRunningCommands(
        string service,
        string failure)
    {
        if (failure is "file" or "directory" && OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file permissions are required.");
        }

        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        using var tls = new ServiceTlsFixture();
        var directory = Path.Combine(folder.Path, "federation");
        var database = Path.Combine(directory, "exchange.db");
        var first = await RunHostAsync(true).ConfigureAwait(false);
        Assert.Equal(0, first.ExitCode);
        var permissions = failure is "file" or "directory";
        if (permissions && !OperatingSystem.IsWindows())
        {
            var target = failure == "file" ? database : directory;
            var mode = File.GetUnixFileMode(target);
            var extra = failure == "file"
                ? UnixFileMode.GroupRead
                : UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
            var exposed = mode | extra;
            File.SetUnixFileMode(target, exposed);
        }
        else
        {
            var sql = failure == "history"
                ? "INSERT INTO __EFMigrationsHistory VALUES ('99990101000001_New', '10.0.16')"
                : "DROP INDEX IX_Traffic_ClientId_Day; CREATE INDEX IX_Traffic_ClientId_Day ON Traffic(ClientId, Day)";
            RestorePreparationTests.Write(database, sql);
        }

        var original = await File.ReadAllBytesAsync(database, ct).ConfigureAwait(false);
        var expected = permissions ? "permissions" : "incompatible";
        foreach (var command in new[] { true, false })
        {
            var result = await RunHostAsync(command).ConfigureAwait(false);
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("exchange.db", result.Error, StringComparison.Ordinal);
            Assert.Contains(expected, result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Unhandled exception", result.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Now listening", result.Output, StringComparison.OrdinalIgnoreCase);
            var after = await File.ReadAllBytesAsync(database, ct).ConfigureAwait(false);
            Assert.Equal(original, after);
        }

        var backups = Directory.GetFiles(directory, "backup-*.db");
        Assert.Empty(backups);

        Task<(int ExitCode, string Output, string Error)> RunHostAsync(bool command)
        {
            var name = $"AmneziaGeo.Server.{service}.Host.dll";
            var assembly = Path.Combine(AppContext.BaseDirectory, name);
            var start = StartInfo(assembly);
            start.Environment[$"{service}__Directory"] = folder.Path;
            start.Environment[$"{service}__Certificate"] = tls.Chain;
            start.Environment[$"{service}__CertificateKey"] = tls.Key;
            start.Environment[$"{service}__Listen__0"] = "127.0.0.1";
            if (command)
            {
                start.ArgumentList.Add("federation");
                start.ArgumentList.Add("list");
            }

            return RunAsync(start, ct);
        }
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
        var cli = typeof(Context).Assembly.Location;
        var start = StartInfo(cli);
        start.ArgumentList.Add("role");
        start.ArgumentList.Add("list");
        start.ArgumentList.Add("--db");
        start.ArgumentList.Add(database);
        start.Environment[ServerDatabase.PathVariable] = database;
        start.Environment[Context.KeyVariable] = key;
        var result = await RunAsync(start, ct).ConfigureAwait(false);
        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("incompatible or incomplete", result.Error, StringComparison.Ordinal);
        Assert.Contains("verified backup", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", result.Error, StringComparison.Ordinal);
    }

    private static ProcessStartInfo StartInfo(string executable)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var assembly = typeof(DatabaseStartupTests).Assembly.Location;
        var runtime = Path.ChangeExtension(assembly, ".runtimeconfig.json");
        var dependencies = Path.ChangeExtension(assembly, ".deps.json");
        return new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "exec", "--runtimeconfig", runtime, "--depsfile", dependencies, executable }
        };
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        ProcessStartInfo start,
        CancellationToken ct)
    {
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
        return (process.ExitCode, text, reason);
    }
}
