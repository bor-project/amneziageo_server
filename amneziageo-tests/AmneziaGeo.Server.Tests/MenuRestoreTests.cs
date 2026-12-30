using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class MenuRestoreTests
{
    [Fact]
    public async Task LocalRestoreIncludesTheSnapshotJournalAndKeepsAStoppedPanelStopped()
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        using var folder = new MenuDockerTests.Folder();
        var snapshot = folder.Write("original.db", "");
        var db = folder.Write("server.db", "live");
        var ct = TestContext.Current.CancellationToken;
        await RestorePreparationTests.CreatePreviousAsync(snapshot, ct).ConfigureAwait(false);
        var settings = $"Data Source={snapshot};Pooling=False";
        using var writer = new SqliteConnection(settings);
        writer.Open();
        using var create = writer.CreateCommand();
        create.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA wal_autocheckpoint = 0;
            """ + RestorePreparationTests.AddRole;
        create.ExecuteNonQuery();
        var journal = snapshot + "-wal";
        var entries = File.ReadAllBytes(journal);
        Assert.NotEmpty(entries);
        var cli = Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.Server.Cli.dll");
        var command = $$"""
            export AMNEZIAGEO_DB='{{db}}'
            kind() { printf package; }
            data_dir() { printf '%s' '{{folder.Path}}'; }
            cli() { dotnet '{{cli}}' "$@"; }
            panel_state() { printf stopped; }
            stop_panel() { :; }
            start_panel() { echo started; }
            restore_copy '{{snapshot}}' local
            """;
        var result = await MenuQuestionsTests.RunAsync(command, "").ConfigureAwait(false);
        Assert.Equal(0, result.Exit);
        Assert.DoesNotContain("started", result.Told, StringComparison.Ordinal);
        var remaining = File.ReadAllBytes(journal);
        Assert.Equal(entries, remaining);
        var restored = $"Data Source={db};Pooling=False";
        using var reader = new SqliteConnection(restored);
        reader.Open();
        using var query = reader.CreateCommand();
        var previous = RestorePreparationTests.Version(snapshot);
        var current = RestorePreparationTests.Version(db);
        var newest = DatabaseCheck.Newest();
        Assert.Equal(RestorePreparationTests.Previous, previous);
        Assert.Equal(newest, current);
        query.CommandText = "SELECT Id FROM AspNetRoles WHERE Name = 'backup'";
        var value = query.ExecuteScalar();
        Assert.Equal(42L, value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RawRestoreUpgradesTheIncomingCopyBeforeStoppingThePanel(bool compatible)
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        var ct = TestContext.Current.CancellationToken;
        using var folder = new MenuDockerTests.Folder();
        var backup = folder.Write("input.db", "");
        var db = folder.Write("server.db", "live");
        await RestorePreparationTests.CreatePreviousAsync(backup, ct).ConfigureAwait(false);
        if (!compatible)
        {
            RestorePreparationTests.Write(backup, "CREATE TABLE XrayInterfaces(Id INT)");
        }

        var source = File.ReadAllBytes(backup);
        var cli = Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.Server.Cli.dll");
        var command = $$"""
            export AMNEZIAGEO_DB='{{db}}'
            kind() { printf package; }
            data_dir() { printf '%s' '{{folder.Path}}'; }
            cli() { if [ "$1" = backup ]; then dotnet '{{cli}}' "$@"; fi; }
            panel_state() { printf running; }
            stop_panel() { echo stopped; }
            start_panel() { echo started; }
            fit_host() { :; }
            show_address() { :; }
            restore_copy '{{backup}}'
            """;
        var result = await MenuQuestionsTests.RunAsync(command, "").ConfigureAwait(false);
        var expectedExit = compatible ? 0 : 1;
        Assert.Equal(expectedExit, result.Exit);
        var stopped = result.Told.Contains("stopped", StringComparison.Ordinal);
        Assert.Equal(compatible, stopped);
        var untouched = File.ReadAllBytes(backup);
        Assert.Equal(source, untouched);
        var leftovers = Directory.GetFiles(folder.Path, ".amneziageo-restore.*");
        Assert.Empty(leftovers);
        if (compatible)
        {
            var version = RestorePreparationTests.Version(db);
            var newest = DatabaseCheck.Newest();
            Assert.Equal(newest, version);
        }
        else
        {
            var content = File.ReadAllText(db);
            Assert.Equal("live", content);
        }
    }

    [Fact]
    public async Task FailedSwapRestoresTheLiveDatabaseAndItsJournals()
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        using var folder = new MenuDockerTests.Folder();
        var snapshot = folder.Write("copy.db", "backup");
        var db = folder.Write("server.db", "live");
        var journal = folder.Write("server.db-wal", "live-wal");
        var command = $$"""
            kind() { printf package; }
            data_dir() { printf '%s' '{{folder.Path}}'; }
            cli() { echo ok; }
            panel_state() { printf running; }
            stop_panel() { :; }
            start_panel() { echo started; }
            mv() { if [ "$1" = -Tf ]; then return 1; fi; command mv "$@"; }
            restore_copy '{{snapshot}}'
            """;
        var result = await MenuQuestionsTests.RunAsync(command, "").ConfigureAwait(false);
        Assert.NotEqual(0, result.Exit);
        Assert.Contains("started", result.Told, StringComparison.Ordinal);
        var live = File.ReadAllText(db);
        var entries = File.ReadAllText(journal);
        Assert.Equal("live", live);
        Assert.Equal("live-wal", entries);
    }

    [Theory]
    [InlineData("package", true, true)]
    [InlineData("docker", true, true)]
    [InlineData("docker", true, false)]
    [InlineData("container", true, true)]
    [InlineData("package", false, true)]
    [InlineData("docker", false, true)]
    public async Task ValidatesTheStagedCopyBeforeRestoring(string kind, bool accept, bool stopSucceeded)
    {
        Skip.IfNot(OperatingSystem.IsLinux());
        using var folder = new MenuDockerTests.Folder();
        var backup = folder.Write("input copy.db", "backup");
        var database = folder.Write("server.db", "live");
        var (exit, told, error) = await MenuQuestionsTests.RunAsync(
            $"target='{folder.Path}'; original='{backup}'; kind() {{ printf '%s' {kind}; }}; data_dir() {{ printf '%s' \"$target\"; }}; " +
            "cli() { if [ \"$1 $2\" = 'backup prepare' ]; then " +
            "[ \"${4:-}\" = --database ] || return 10; " +
            "if [ \"$(kind)\" = docker ]; then folder=/var/lib/amneziageo-server; else folder=$target; fi; " +
            "[[ \"$3\" = \"$folder\"/.amneziageo-restore.* ]] && [ \"$(cat \"$target/${3##*/}\")\" = backup ] || return 11; " +
            "printf changed > \"$original\"; " +
            (accept ? "echo ok; " : "echo 'missing TLS material'; return 1; ") +
            $"fi; }}; stop_panel() {{ echo stopped; return {(stopSucceeded ? 0 : 1)}; }}; " +
            "fit_host() { :; }; start_panel() { :; }; show_address() { :; }; " +
            "restore_copy \"$original\"",
            "").ConfigureAwait(true);

        var restore = accept && stopSucceeded;
        Assert.Equal(restore ? 0 : 1, exit);
        Assert.Equal(restore ? "backup" : "live", File.ReadAllText(database));
        Assert.Equal("changed", File.ReadAllText(backup));
        Assert.Empty(Directory.GetFiles(folder.Path, ".amneziageo-restore.*"));
        Assert.Equal(accept, told.Contains("stopped", StringComparison.Ordinal));
        Assert.Equal(!accept, error.Contains("missing TLS material", StringComparison.Ordinal));
    }
}
