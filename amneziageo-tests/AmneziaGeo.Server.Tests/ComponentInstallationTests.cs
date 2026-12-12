using System.Net;
using System.Net.Http.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Updates;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Tests;

public sealed class ComponentInstallationTests
{
    [Fact]
    public void KeepsThePanelAndPeerManagementWithoutLocalRoles()
    {
        var roles = new LocalRoles(false, false, false, false);
        foreach (var path in new[] { "/api/configs", "/api/panel/awg", "/api/CLIENTS/5", "/api/proxies",
            "/api/subscription", "/api/client-updates", "/api/balancers", "/api/templates/routing" })
        {
            Assert.False(roles.Allows(path));
        }

        Assert.True(roles.Allows("/api/federation/peers"));
        Assert.True(roles.Allows("/api/components/proxy/installation"));
        Assert.True(roles.Allows("/api/panel"));
        Assert.True(roles.With("proxy", true).Allows("/api/proxies"));
        Assert.Throws<ArgumentOutOfRangeException>(() => roles.With("configs", true));
    }

    [Fact]
    public async Task ChangesOnlyLocalRolesAndRetainsTheirStateAcrossRestarts()
    {
        using var bench = new Bench();
        var directory = Directory.CreateTempSubdirectory("roles-");
        try
        {
            await using (var app = await StartAsync(bench, directory).ConfigureAwait(false))
            {
                using var api = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
                var saved = app.Services.GetRequiredService<LocalComponents>();
                using var unsupported = await api.PutAsJsonAsync("/api/components/configs/installation",
                    new { installed = false }).ConfigureAwait(false);
                Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
                using var empty = await api.PutAsJsonAsync("/api/components/proxy/installation", new { }).ConfigureAwait(false);
                Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
                foreach (var role in new[] { "amnezia", "proxy", "updates", "subscriptions" })
                {
                    api.DefaultRequestHeaders.Add("X-View", "read");
                    await ChangeAsync(api, role, false, HttpStatusCode.Forbidden).ConfigureAwait(false);
                    api.DefaultRequestHeaders.Remove("X-View");
                    await ChangeAsync(api, role, true).ConfigureAwait(false);
                    Assert.True(saved.Catalog.Of(role).Installed);
                    await ChangeAsync(api, role, false).ConfigureAwait(false);
                    Assert.False(saved.Catalog.Of(role).Installed);
                }

                Assert.False(app.Services.GetRequiredService<FrontOptions>().Enabled);
                Assert.False(app.Services.GetRequiredService<EndpointRuntime>().Running);
                Assert.False(app.Services.GetRequiredService<SubscriptionState>().Current.IsEnabled);
                using var blocked = await api.PutAsJsonAsync("/api/panel/awg", new { running = true }).ConfigureAwait(false);
                Assert.Equal(HttpStatusCode.NotFound, blocked.StatusCode);
                Assert.False(app.Services.GetRequiredService<EndpointRuntime>().Running);
            }

            await using var restarted = await StartAsync(bench, directory).ConfigureAwait(false);
            using var second = new HttpClient { BaseAddress = new Uri(restarted.Urls.Single()) };
            var local = restarted.Services.GetRequiredService<LocalComponents>();
            Assert.Equal(new LocalRoles(false, false, false, false), local.Roles);
            Assert.False(restarted.Services.GetRequiredService<SubscriptionState>().Current.IsEnabled);
            await ChangeAsync(second, "proxy", true).ConfigureAwait(false);
            Assert.Equal(new LocalRoles(false, true, false, false), local.Roles);
            Assert.True(restarted.Services.GetRequiredService<FrontOptions>().Enabled);
            await ChangeAsync(second, "subscriptions", true).ConfigureAwait(false);
            Assert.True(restarted.Services.GetRequiredService<SubscriptionState>().Current.IsEnabled);
            await ChangeAsync(second, "amnezia", true).ConfigureAwait(false);
            Assert.True(restarted.Services.GetRequiredService<EndpointRuntime>().Running);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ListsAllPeerRolesWithoutExposingThePanelPathOrPolicy()
    {
        using var bench = new Bench();
        var directory = Directory.CreateTempSubdirectory("roles-");
        try
        {
            var store = new FederationStore(bench.Db);
            var roles = """[{"role":"proxy","direction":"receive"},{"role":"subscriptions","direction":"receive"}]""";
            Assert.True(await store.AddPeerAsync(Guid.NewGuid(), "https://peer.example.org:8443/private-path/",
                roles, DateTimeOffset.UtcNow, default).ConfigureAwait(false));
            await using var app = await StartAsync(bench, directory).ConfigureAwait(false);
            using var api = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            app.Services.GetRequiredService<LocalComponents>().Set(new(false, false, false, false));
            api.DefaultRequestHeaders.Add("X-View", "read");
            var list = await api.GetStringAsync("/api/components/peers").ConfigureAwait(false);
            Assert.Contains("peer.example.org:8443", list, StringComparison.Ordinal);
            Assert.Contains("proxy", list, StringComparison.Ordinal);
            Assert.Contains("subscriptions", list, StringComparison.Ordinal);
            Assert.DoesNotContain("private-path", list, StringComparison.Ordinal);
            Assert.DoesNotContain("policy", list, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("credentials", list, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("[]", await api.GetStringAsync("/api/components/tunnels").ConfigureAwait(false));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevertsTheListenerAndCatalogIfTheManifestCannotBeWritten()
    {
        using var bench = new Bench();
        var directory = Directory.CreateTempSubdirectory("roles-");
        try
        {
            await using var app = await StartAsync(bench, directory).ConfigureAwait(false);
            using var api = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var local = app.Services.GetRequiredService<LocalComponents>();
            var state = app.Services.GetRequiredService<SubscriptionState>();
            var original = state.Current;
            Assert.True(local.Catalog.Subscriptions.Installed);
            Assert.True(original.IsEnabled);
            directory.CreateSubdirectory("installed-roles.json");
            await ChangeAsync(api, "subscriptions", false, HttpStatusCode.Conflict).ConfigureAwait(false);
            Assert.True(local.Catalog.Subscriptions.Installed);
            Assert.Equal(original.Path, state.Current.Path);
            Assert.True(state.Current.IsEnabled);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task ChangeAsync(HttpClient api, string role, bool installed, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await api.PutAsJsonAsync($"/api/components/{role}/installation", new { installed }).ConfigureAwait(false);
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task<WebApplication> StartAsync(Bench bench, DirectoryInfo directory)
    {
        var app = await PlainWireGuardApiTests.CreateAsync(bench, configureServices: services =>
        {
            services.AddSingleton(new PanelHealth(string.Empty, Path.Combine(directory.FullName, "health")));
            services.AddSingleton(new UpdateOptions());
            services.AddSingleton(provider => new LocalComponents(provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<PanelHealth>(), provider.GetRequiredService<ClientUpdateState>(),
                provider.GetRequiredService<ILogger<LocalComponents>>(), directory.FullName));
            services.AddSingleton<ComponentRuntime>();
        }, configure: app =>
        {
            app.Use(async (context, next) =>
            {
                if (context.Request.Headers.ContainsKey("X-View"))
                {
                    context.Items["amneziageo.caller"] = new Principal(1, "viewer", AuthScheme.Password, 1,
                        new HashSet<string> { Scopes.ReadState }, "viewer");
                }

                await next(context).ConfigureAwait(false);
            });
            app.UseInstalledComponents();
            app.MapComponents();
            app.MapAwg();
        }).ConfigureAwait(false);
        await app.Services.GetRequiredService<LocalComponents>().LoadAsync(default).ConfigureAwait(false);
        await app.Services.GetRequiredService<SubscriptionServer>().StartAsync(default).ConfigureAwait(false);
        await app.Services.GetRequiredService<ClientUpdateServer>().StartAsync(default).ConfigureAwait(false);

        return app;
    }
}
