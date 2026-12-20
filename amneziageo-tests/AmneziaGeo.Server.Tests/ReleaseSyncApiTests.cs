using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Tests;

public sealed class ReleaseSyncApiTests : IDisposable
{
    private const string Sync = "/api/client-updates/sync";
    private const string Official = ReleaseSyncConfiguration.Official;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("amneziageo-sync-api-");

    [Fact]
    public void ResetReadsUpdatedTerminalSettingsAndKeepsOtherSources()
    {
        var file = Path.Combine(_folder.FullName, "github-defaults");
        File.WriteAllLines(file, new[] { Official, "beta", "manual" });
        var preset = ReleasePreset.Read(_folder.FullName);
        var other = new GitHubReleaseSource("https://github.com/acme/client", false, true);
        var original = new ReleaseSyncOptions(true, [other]);
        var applied = ReleaseSyncConfiguration.ApplyPreset(original, preset);
        Assert.False(applied.Github[1].Automatic);
        Assert.False(applied.Github[1].Stable);
        File.WriteAllLines(file, new[] { Official, "both", "auto" });
        var updated = ReleasePreset.Read(_folder.FullName);
        var reset = ReleaseSyncConfiguration.ApplyPreset(applied, updated);
        Assert.True(reset.Automatic);
        Assert.Equal(2, reset.Github.Length);
        Assert.Equal(other, reset.Github[0]);
        Assert.True(reset.Github[1].Stable);
        Assert.True(reset.Github[1].Beta);
        Assert.Null(reset.Github[1].Automatic);
        const string replacement = "https://github.com/acme/new";
        File.WriteAllLines(file, new[] { replacement, "stable", "auto" });
        var changed = ReleasePreset.Read(_folder.FullName);
        var switched = ReleaseSyncConfiguration.ApplyPreset(reset, changed);
        Assert.Equal(2, switched.Github.Length);
        Assert.Equal(other, switched.Github[0]);
        Assert.Equal(replacement, switched.Github[1].Url);
    }

    public void Dispose()
    {
        var path = Path.Combine(_folder.FullName, "federation", "exchange.db");
        var options = new StandaloneFederationOptions("updates", true, path);
        using var connection = new SqliteConnection(options.ConnectionString);
        SqliteConnection.ClearPool(connection);
        Pools.ClearUnder(_folder.FullName);
        _folder.Delete(recursive: true);
    }

    [Fact]
    public async Task DefaultsKeepTheFirstSnapshotAndRestoreTheServerAndAllSources()
    {
        using var bench = new Bench();
        var store = new ClientUpdateStore(bench.Db);
        var extra = new ClientUpdateSource("https://mirror.example.org/feed/", "");
        var original = new ClientUpdateSettings
        {
            IsEnabled = false,
            Default = false,
            Directory = _folder.FullName,
            Path = "custom",
            Token = UpdateToken.Make(),
            AdditionalSources = [extra],
        };
        var alternate = new GitHubReleaseSource("https://github.com/acme/client", false, true);
        var previous = new ReleaseSyncOptions(false, [alternate]);
        var json = System.Text.Json.JsonSerializer.Serialize(previous);
        await store.SaveAsync(original, default, json).ConfigureAwait(false);

        var app = await PanelAsync(bench).ConfigureAwait(false);
        await using (app.ConfigureAwait(false))
        {
            using var api = Client(app);
            var first = await api.GetFromJsonAsync<ReleaseSyncStatus>(Sync).ConfigureAwait(false);
            Assert.False(first!.Available);
            Assert.False(first.CanRestore);

            var applied = await PostAsync(api, Sync + "/defaults").ConfigureAwait(false);
            Assert.True(applied.CanRestore);
            Assert.True(applied.Available);
            Assert.False(applied.Automatic);
            Assert.Equal(alternate, applied.Github[0]);
            Assert.Equal(2, applied.Github.Length);
            var expected = new GitHubReleaseSource(Official, true, false) { IsDefault = true, Automatic = true };
            Assert.Equal(expected, applied.Github[1]);

            var repeated = await PostAsync(api, Sync + "/defaults").ConfigureAwait(false);
            Assert.Equal(applied.Github, repeated.Github);
            var local = await store.ReadAsync(default).ConfigureAwait(false);
            Assert.True(local.IsEnabled);
            Assert.True(local.Default);
            Assert.Equal(original.Token, local.Token);
            Assert.Equal(original.Path, local.Path);
            Assert.Equal(original.Directory, local.Directory);
            var release = new ReleaseStore(_folder.FullName);
            await release.CreateAsync("2.0.10.0", "stable", null, default).ConfigureAwait(false);

            var status = await api.GetStringAsync(Sync).ConfigureAwait(false);
            Assert.DoesNotContain(original.Token, status, StringComparison.Ordinal);
            Assert.DoesNotContain(extra.Url, status, StringComparison.Ordinal);
            var update = new ReleaseSyncSetting(false, [expected with { Automatic = null }]);
            using var changed = await api.PutAsJsonAsync(Sync, update).ConfigureAwait(false);
            changed.EnsureSuccessStatusCode();
        }

        var restarted = await PanelAsync(bench).ConfigureAwait(false);
        await using (restarted.ConfigureAwait(false))
        {
            using var api = Client(restarted);
            var restored = await PostAsync(api, Sync + "/restore").ConfigureAwait(false);
            Assert.False(restored.CanRestore);
            Assert.False(restored.Automatic);
            Assert.False(restored.Available);
            var repository = Assert.Single(restored.Github);
            Assert.Equal(alternate, repository);
            var saved = await store.ReadAsync(default).ConfigureAwait(false);
            var additional = Assert.Single(saved.AdditionalSources);
            Assert.Equal(extra, additional);
            var comparable = saved with { AdditionalSources = original.AdditionalSources };
            Assert.Equal(original, comparable);
            var release = new ReleaseStore(_folder.FullName);
            var page = release.List(1, 10);
            Assert.Equal(1, page.Total);
            using var again = await api.PostAsync(Sync + "/restore", null).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }
    }

    [Fact]
    public async Task UpgradeKeepsAnExistingServerAndItsAdditionalSources()
    {
        using var bench = new Bench();
        var store = new ClientUpdateStore(bench.Db);
        var alternate = new ClientUpdateSource("https://mirror.example.org/feed/", "");
        var original = new ClientUpdateSettings
        {
            IsEnabled = true, Token = UpdateToken.Make(), Path = "custom", AdditionalSources = [alternate],
        };
        await store.SaveAsync(original, default).ConfigureAwait(false);
        var legacy = await LegacyDatabase.FromAsync(bench.Db, "DnsExpiry").ConfigureAwait(false);
        await using (legacy.ConfigureAwait(false))
        {
            await legacy.MigrateAsync().ConfigureAwait(false);
            var upgraded = new ClientUpdateStore(legacy.Db);
            var (held, sync) = await upgraded.ReadWithSyncAsync(default).ConfigureAwait(false);
            Assert.Null(sync);
            var additional = Assert.Single(held.AdditionalSources);
            Assert.Equal(alternate, additional);
            var comparable = held with { AdditionalSources = original.AdditionalSources };
            Assert.Equal(original, comparable);
        }
    }

    [Fact]
    public async Task InvalidEditsDoNotReplaceAnExistingSourceOrDisableTheOldAutomaticFlag()
    {
        using var bench = new Bench();
        var store = new ClientUpdateStore(bench.Db);
        var settings = new ClientUpdateSettings
        {
            IsEnabled = true, Directory = _folder.FullName, Path = "feed", Token = UpdateToken.Make(),
        };
        await store.SaveAsync(settings, default).ConfigureAwait(false);
        var flag = Path.Combine(_folder.FullName, ".federation-auto-sync");
        File.WriteAllText(flag, "");
        var app = await PanelAsync(bench).ConfigureAwait(false);
        await using (app.ConfigureAwait(false))
        {
            using var api = Client(app);
            var first = await api.GetFromJsonAsync<ReleaseSyncStatus>(Sync).ConfigureAwait(false);
            Assert.True(first!.Automatic);
            var valid = new GitHubReleaseSource(Official, true, true);
            var duplicate = valid with { Url = "https://github.com/Bor-project/AmneziaGeo.git/" };
            var credentials = valid with { Url = "https://user:token@github.com/org/client" };
            var empty = valid with { Stable = false, Beta = false };
            var excess = Enumerable.Range(1, 9).Select(i => valid with { Url = $"https://github.com/owner/repo{i}" }).ToArray();
            GitHubReleaseSource[][] cases = [[valid, duplicate], [credentials], [empty], excess, [null!]];
            foreach (var sources in cases)
            {
                var invalid = new ReleaseSyncSetting(false, sources);
                using var result = await api.PutAsJsonAsync(Sync, invalid).ConfigureAwait(false);
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            }

            var unchanged = await api.GetFromJsonAsync<ReleaseSyncStatus>(Sync).ConfigureAwait(false);
            Assert.True(unchanged!.Automatic);
            Assert.Empty(unchanged.Github);
            var edit = new ReleaseSyncSetting(false, [duplicate]);
            using var saved = await api.PutAsJsonAsync(Sync, edit).ConfigureAwait(false);
            saved.EnsureSuccessStatusCode();
            var updated = await api.GetFromJsonAsync<ReleaseSyncStatus>(Sync).ConfigureAwait(false);
            Assert.False(updated!.Automatic);
            var source = Assert.Single(updated.Github);
            Assert.Equal(valid, source);
        }
    }

    [Fact]
    public async Task StandaloneAutomaticallyMirrorsWithoutLinksAndRequiresTheAdminToken()
    {
        const string prefix = "/feed";
        const string path = prefix + "/sync";
        var token = UpdateToken.Make();
        var release = new ReleaseStore(_folder.FullName);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await builder.AddStandaloneUpdateFederationAsync(release, default).ConfigureAwait(false);
        var handler = new GitHubReleaseFeedTests.Requests();
        const string tag = "v2.0.10.0";
        var fixture = new GitHubReleaseFeedTests.Fixture(tag);
        var row = fixture.Row();
        handler.Page("https://api.github.com/repos/bor-project/amneziageo/releases?per_page=100", [row]);
        handler.File(fixture.ManifestUrl, fixture.Manifest);
        const string file = "AmneziaGeo-2.0.10.0-win-x64.exe";
        handler.File(Official + "/releases/download/" + tag + "/" + file, fixture.Bytes);
        handler.NotModified();
        builder.Services.AddHttpClient<GitHubReleaseFeed>().ConfigurePrimaryHttpMessageHandler(() => handler);
        var app = builder.Build();
        await using (app.ConfigureAwait(false))
        {
            app.MapStandaloneReleaseSync(prefix, token);
            app.MapFallback("{**path}", async context =>
            {
                await UpdateApi.TryAnswerAsync(context, prefix, release, http => UpdateToken.Holds(http, token)).ConfigureAwait(false);
            });
            await app.StartAsync().ConfigureAwait(false);
            using var admin = Client(app);
            using var client = Client(app);
            using var unauthorized = await client.GetAsync(path).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using var rejected = await client.PostAsync(path + "/defaults", null).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var status = await PostAsync(admin, path + "/defaults").ConfigureAwait(false);
            Assert.True(status.Automatic);
            Assert.True(status.Running || status.Last is not null);
            using var timeout = new CancellationTokenSource(15000);
            while (status.Running)
            {
                await Task.Delay(50, timeout.Token).ConfigureAwait(false);
                status = await admin.GetFromJsonAsync<ReleaseSyncStatus>(path, timeout.Token).ConfigureAwait(false);
                Assert.NotNull(status);
            }

            Assert.Equal(1, status.Last?.Downloaded);
            var manifest = await client.GetStringAsync(prefix + "/stable/update.json").ConfigureAwait(false);
            Assert.DoesNotContain("github", manifest, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, manifest, StringComparison.Ordinal);
            var again = await PostAsync(admin, path).ConfigureAwait(false);
            Assert.Equal(0, again.Last?.Downloaded);
            Assert.Equal(1, again.Last?.Skipped);
            Assert.Empty(handler.Pending);
            var restored = await PostAsync(admin, path + "/restore").ConfigureAwait(false);
            Assert.Empty(restored.Github);
            Assert.False(restored.Automatic);
            var privateMode = new ReleaseSyncSetting(false, LinkedOnly: true);
            using var refused = await client.PutAsJsonAsync(path, privateMode).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            using var saved = await admin.PutAsJsonAsync(path, privateMode).ConfigureAwait(false);
            saved.EnsureSuccessStatusCode();
            var restricted = await admin.GetFromJsonAsync<ReleaseSyncStatus>(path).ConfigureAwait(false);
            Assert.NotNull(restricted);
            Assert.True(restricted.LinkedOnly);
            using var index = await client.GetAsync(prefix + "/stable/update.json").ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, index.StatusCode);
            using var download = await client.GetAsync(prefix + "/releases/" + tag + "/" + file).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
            using var head = new HttpRequestMessage(HttpMethod.Head, prefix + "/stable/" + file);
            using var probe = await client.SendAsync(head).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
            using var details = await admin.GetAsync(prefix + "/releases/" + tag).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, details.StatusCode);
            var publicMode = privateMode with { LinkedOnly = false };
            using var resumed = await admin.PutAsJsonAsync(path, publicMode).ConfigureAwait(false);
            resumed.EnsureSuccessStatusCode();
            var copy = await client.GetByteArrayAsync(prefix + "/stable/" + file).ConfigureAwait(false);
            Assert.Equal(fixture.Bytes, copy);
            await app.StopAsync().ConfigureAwait(false);
        }
    }

    private static async Task<WebApplication> PanelAsync(Bench bench)
    {
        var catalog = new ReleaseStore(bench.DatabasePath + ".mirror");
        var app = await PlainWireGuardApiTests.CreateAsync(bench,
            configure: panel => panel.MapClientUpdates(),
            configureServices: services =>
            {
                services.AddSingleton(catalog);
                services.AddSingleton<IFederationAvailability, StandaloneUpdateCatalog>();
                services.AddSingleton<IFederationCatalogSource, StandaloneUpdateCatalog>();
                services.AddSingleton<IFederationTransport, FederationTransport>();
                services.AddSingleton<FederationOperations>();
                services.AddSingleton<FederationSignatures>();
                services.AddScoped<FederationSync>();
            }).ConfigureAwait(false);
        var server = app.Services.GetRequiredService<ClientUpdateServer>();
        await server.StartAsync(default).ConfigureAwait(false);
        return app;
    }

    private static HttpClient Client(WebApplication app)
    {
        var url = app.Urls.Single();
        return new HttpClient { BaseAddress = new Uri(url) };
    }

    private static async Task<ReleaseSyncStatus> PostAsync(HttpClient client, string path)
    {
        using var response = await client.PostAsync(path, null).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<ReleaseSyncStatus>().ConfigureAwait(false);
        Assert.NotNull(status);
        return status;
    }
}
