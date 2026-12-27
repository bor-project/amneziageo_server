using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Balancers;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Exchange;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed class BalanceSettingsTests
{
    private const string SettingsPath = "balancers/settings";

    [Fact]
    public async Task SettingsApiProtectsWritesAndPreservesTheLastValidLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var app = RoutingEndpointTests.CreateApp(bench, 0);
        await using var release = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        try
        {
            var url = app.Urls.Single() + "/api/";
            var address = new Uri(url);
            using var api = new HttpClient { BaseAddress = address };
            api.DefaultRequestHeaders.Add("X-Test-Readonly", "1");
            var initial = await api.GetFromJsonAsync<JsonElement>(SettingsPath, ct).ConfigureAwait(false);
            var defaultLimit = initial.GetProperty("maxMembers").GetInt32();
            Assert.Equal(16, defaultLimit);
            var raised = new { maxMembers = 20 };
            using var denied = await api.PutAsJsonAsync(SettingsPath, raised, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            api.DefaultRequestHeaders.Remove("X-Test-Readonly");
            var unchanged = await bench.Balancers.SettingsAsync(ct).ConfigureAwait(false);
            Assert.Equal(16, unchanged.MaxMembers);

            using var updated = await api.PutAsJsonAsync(SettingsPath, raised, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            var body = await updated.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
            var saved = body.GetProperty("maxMembers").GetInt32();
            Assert.Equal(20, saved);

            var members = Members(17);
            var draft = new BalanceRequest("pool", false, "priority", members);
            using var created = await api.PostAsJsonAsync("balancers", draft, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var group = await created.Content.ReadFromJsonAsync<BalanceResponse>(ct).ConfigureAwait(false);
            Assert.NotNull(group);
            Assert.Equal(members, group.Members);

            await AssertRefusedAsync(api, 0, HttpStatusCode.BadRequest, "bad-balance-limit", ct).ConfigureAwait(false);
            await AssertRefusedAsync(api, -1, HttpStatusCode.BadRequest, "bad-balance-limit", ct).ConfigureAwait(false);
            await AssertRefusedAsync(api, 16, HttpStatusCode.Conflict, "balance-limit-in-use", ct).ConfigureAwait(false);
            var current = await api.GetFromJsonAsync<BalanceSettings>(SettingsPath, ct).ConfigureAwait(false);
            Assert.NotNull(current);
            Assert.Equal(20, current.MaxMembers);
            var retained = await bench.Balancers.FindAsync(group.Id, ct).ConfigureAwait(false);
            Assert.NotNull(retained);
            Assert.Equal(members, retained.Members);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task NewAndEditedGroupsUseTheLimitSavedByAnotherScope()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var store = bench.Balancers;
        var members = Members(17);
        var draft = BalanceDefaults.Fresh("pool") with { Members = members };
        var refused = await store.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.Equal("too-many-members", refused.Code);

        var limit = new BalanceSettings(18);
        using (var scope = bench.Scopes.CreateScope())
        {
            var writer = scope.ServiceProvider.GetRequiredService<BalanceStore>();
            var error = await writer.SaveSettingsAsync(limit, ct).ConfigureAwait(false);
            Assert.Null(error);
        }

        var saved = await store.SettingsAsync(ct).ConfigureAwait(false);
        Assert.Equal(limit, saved);
        var created = await store.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var id = created.Record!.Id;
        var fullMembers = Members(18);
        var full = draft with { Members = fullMembers };
        var updated = await store.ChangeAsync(id, full, ct).ConfigureAwait(false);
        Assert.True(updated.IsOk, updated.Message);

        var oversizedMembers = Members(19);
        var oversized = draft with { Members = oversizedMembers };
        var rejected = await store.ChangeAsync(id, oversized, ct).ConfigureAwait(false);
        Assert.Equal("too-many-members", rejected.Code);
        var retained = await store.FindAsync(id, ct).ConfigureAwait(false);
        Assert.NotNull(retained);
        Assert.Equal(fullMembers, retained.Members);
    }

    [Fact]
    public async Task HolderChecksUseTheCurrentLimitAndAllowKeepingAnExistingMember()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var store = bench.Balancers;
        var members = Members(16);
        var draft = BalanceDefaults.Fresh("pool") with { Members = members };
        var created = await store.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var holders = new[] { created.Record!.Id };
        var limit = new BalanceSettings(17);
        var error = await store.SaveSettingsAsync(limit, ct).ConfigureAwait(false);
        Assert.Null(error);
        var allowed = await store.RefuseHoldersAsync("k17", holders, ct).ConfigureAwait(false);
        Assert.Null(allowed);
        await store.HoldAsync("k17", holders, ct).ConfigureAwait(false);
        var unchanged = await store.RefuseHoldersAsync("k17", holders, ct).ConfigureAwait(false);
        Assert.Null(unchanged);
        var rejected = await store.RefuseHoldersAsync("k18", holders, ct).ConfigureAwait(false);
        Assert.Equal("too-many-members", rejected?.Code);

        var smaller = new BalanceSettings(16);
        var conflict = await store.SaveSettingsAsync(smaller, ct).ConfigureAwait(false);
        Assert.Equal("balance-limit-in-use", conflict?.Code);
        await store.HoldAsync("k17", [], ct).ConfigureAwait(false);
        var lowered = await store.SaveSettingsAsync(smaller, ct).ConfigureAwait(false);
        Assert.Null(lowered);
        var refused = await store.RefuseHoldersAsync("k17", holders, ct).ConfigureAwait(false);
        Assert.Equal("too-many-members", refused?.Code);
        using var scope = bench.Scopes.CreateScope();
        var reader = scope.ServiceProvider.GetRequiredService<BalanceStore>();
        var saved = await reader.SettingsAsync(ct).ConfigureAwait(false);
        Assert.Equal(smaller, saved);
    }

    [Fact]
    public void RoutingFilesUseTheReceivingServersLimit()
    {
        var members = Members(17);
        var group = new BalancerBlock("pool", 0, true, BalanceStrategy.Priority, members, []);
        var doc = new RoutingDoc(RoutingFile.FormatTag, RoutingFile.CurrentVersion, [], [], [], [])
        {
            Balancers = [group]
        };
        var file = JsonSerializer.Serialize(doc, RoutingFile.Options);
        var rejected = RoutingFile.Read(file);
        Assert.Equal("too-many-members", rejected.Code);
        var settings = new BalanceSettings(17);
        var accepted = RoutingFile.Read(file, settings);
        Assert.True(accepted.IsOk);
        var restored = Assert.Single(accepted.Doc!.Balancers!);
        Assert.Equal(members, restored.Members);
    }

    private static string[] Members(int count) =>
        Enumerable.Range(1, count).Select(index => $"k{index}").ToArray();

    private static async Task AssertRefusedAsync(
        HttpClient api,
        int maxMembers,
        HttpStatusCode status,
        string code,
        CancellationToken ct)
    {
        var settings = new { maxMembers };
        using var response = await api.PutAsJsonAsync(SettingsPath, settings, ct).ConfigureAwait(false);
        Assert.Equal(status, response.StatusCode);
        var failure = await response.Content.ReadFromJsonAsync<Failure>(ct).ConfigureAwait(false);
        Assert.Equal(code, failure?.Error);
    }
}
#pragma warning restore xUnit1030
