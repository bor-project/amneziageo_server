using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Balancers;
using AmneziaGeo.Server.Api.Diagnostics;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Firewall;
using AmneziaGeo.Server.Api.Names;
using AmneziaGeo.Server.Api.Outbounds;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using AmneziaGeo.Server.Routing.Route;
using AmneziaGeo.Server.Routing.Udp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AmneziaGeo.Server.Tests;

public sealed class RoutingEndpointTests
{
    internal static WebApplication CreateApp(Bench bench, int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var retained = builder.Services.Where(one => one.ServiceType == typeof(IHostedService)).ToHashSet();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Configuration["Database:Path"] = bench.DatabasePath;
        builder.Services.AddServerDatabase(bench.DatabasePath, new AuthOptions());
        builder.Services.AddOutbounds(builder.Configuration);
        builder.Services.AddSingleton<UdpPorts>();
        builder.Services.AddResolver();
        builder.Services.AddFirewall();
        builder.Services.AddNames(builder.Configuration);
        builder.Services.AddAccessLog(builder.Configuration);
        builder.Services.AddSingleton<IHostNetwork>(new Ledger());
        builder.Services.AddSingleton<IHostCommands>(new Tools());
        builder.Services.AddSingleton<IAwgDevices>(new Kernel());
        foreach (var descriptor in builder.Services.Where(one => one.ServiceType == typeof(IHostedService) && !retained.Contains(one)).ToArray())
        {
            builder.Services.Remove(descriptor);
        }

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var scopes = context.Request.Headers.ContainsKey("X-Test-Readonly")
                ? new[] { Scopes.ReadState }.ToHashSet()
                : Scopes.All.ToHashSet();
            context.Items["amneziageo.caller"] = new Principal(1, "tester", AuthScheme.Password, 1, scopes, "admin");
            await next(context).ConfigureAwait(false);
        });
        app.MapRules();
        app.MapBalancers();
        app.MapOutbounds();
        return app;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task XrayBalancersPreserveOnlyAwgProxyChoices(bool startWithXray)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var xray = new OutboundConfig
        {
            Name = "xray0", Kind = OutboundKind.Xray, Host = "vpn.example.test", Port = 443, Mtu = 1400,
            Probe = ProbeDefaults.Address, ProbeEvery = ProbeDefaults.Every, XrayCredential = "protected-profile",
            IsEnabled = false,
        };
        var peer = OutboundDefaults.Fresh("peer");
        var awg = OutboundDefaults.Fresh("tunnel") with
        {
            Host = "awg.example.test", PeerKey = peer.PublicKey, Address = ["10.8.0.2/32"], IsEnabled = false,
        };
        var xrayResult = await bench.Outbounds.AddAsync(xray, ct).ConfigureAwait(false);
        var awgResult = await bench.Outbounds.AddAsync(awg, ct).ConfigureAwait(false);
        Assert.True(xrayResult.IsOk, xrayResult.Message);
        Assert.True(awgResult.IsOk, awgResult.Message);

        await using var app = CreateApp(bench, 0);
        await app.StartAsync(ct).ConfigureAwait(false);
        try
        {
            var url = app.Urls.Single() + "/api/";
            var address = new Uri(url);
            using var api = new HttpClient { BaseAddress = address };
            var first = startWithXray ? xray.Name : awg.Name;
            var choices = new Dictionary<string, string> { [first] = "" };
            var members = new[] { first };
            var initial = new BalanceRequest("pool", true, "priority", members, ProxyChoices: choices);
            using var created = await api.PostAsJsonAsync("balancers", initial, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var pool = await created.Content.ReadFromJsonAsync<BalanceResponse>(ct).ConfigureAwait(false);
            Assert.NotNull(pool);
            var path = $"balancers/{pool.Id}";
            var saved = await api.GetFromJsonAsync<BalanceResponse>(path, ct).ConfigureAwait(false);
            Assert.NotNull(saved);
            Assert.Equal(members, saved.Members);
            Assert.Equal("priority", saved.Strategy);
            Assert.DoesNotContain(xray.Name, saved.ProxyChoices.Keys);

            var mixedChoices = new Dictionary<string, string> { [awg.Name] = "" };
            if (!startWithXray)
            {
                mixedChoices.Add(xray.Name, "");
            }

            var mixed = initial with { Strategy = "best", Members = [awg.Name, xray.Name], ProxyChoices = mixedChoices };
            using var update = await api.PutAsJsonAsync(path, mixed, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);

            var invalidChoices = new Dictionary<string, string> { [xray.Name] = "configured" };
            var invalid = mixed with { Strategy = "random", Members = [xray.Name, awg.Name], ProxyChoices = invalidChoices };
            using var refused = await api.PutAsJsonAsync(path, invalid, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            var reason = await refused.Content.ReadFromJsonAsync<Failure>(ct).ConfigureAwait(false);
            Assert.Equal("outbound-proxy-unavailable", reason?.Error);

            var reopened = await api.GetFromJsonAsync<BalanceResponse>(path, ct).ConfigureAwait(false);
            Assert.NotNull(reopened);
            Assert.Equal(mixed.Members, reopened.Members);
            Assert.Equal("best", reopened.Strategy);
            var retained = Assert.Single(reopened.ProxyChoices);
            Assert.Equal(awg.Name, retained.Key);
            Assert.Equal("", retained.Value);
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task RulesAndEntriesUseSeparateApisAndPreserveReferences()
    {
        using var bench = new Bench();
        var inbound = new ConfigEntity { Name = "awg0" };
        bench.Db.Configs.Add(inbound);
        await bench.Db.SaveChangesAsync().ConfigureAwait(false);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        await using var app = CreateApp(bench, port);
        try
        {
            await app.StartAsync().ConfigureAwait(false);
            using var api = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/api/") };
            const string profile = "routing-entries/profiles/internet-only";
            using var missingInbound = await api.PostAsJsonAsync(profile, new { InterfaceIds = new[] { long.MaxValue } }).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, missingInbound.StatusCode);
            api.DefaultRequestHeaders.Add("X-Test-Readonly", "1");
            using var readonlyProfile = await api.PostAsJsonAsync(profile, new { InterfaceIds = new[] { inbound.Id } }).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Forbidden, readonlyProfile.StatusCode);
            api.DefaultRequestHeaders.Remove("X-Test-Readonly");
            var original = await api.GetFromJsonAsync<TrafficRule[]>("traffic-rules").ConfigureAwait(false);
            Assert.Empty(original!);
            bench.Db.Seeds.RemoveRange(bench.Db.Seeds.Where(seed => seed.Name == RouteDefaults.LocalKey));
            await bench.Db.SaveChangesAsync().ConfigureAwait(false);
            await new RouteStore(bench.Db).SeedLocalAsync(default).ConfigureAwait(false);
            using var addedProfile = await api.PostAsJsonAsync(profile, new { InterfaceIds = new[] { inbound.Id } }).ConfigureAwait(false);
            addedProfile.EnsureSuccessStatusCode();
            Assert.True((await addedProfile.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false)).GetProperty("added").GetBoolean());
            using var repeatedProfile = await api.PostAsJsonAsync(profile, new { InterfaceIds = new[] { inbound.Id } }).ConfigureAwait(false);
            repeatedProfile.EnsureSuccessStatusCode();
            Assert.False((await repeatedProfile.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false)).GetProperty("added").GetBoolean());
            var rows = (await api.GetFromJsonAsync<RouteResponse[]>("routing-entries/table").ConfigureAwait(false))!;
            var local = Assert.Single(rows, route => route.IsBundled && !route.IsDefault);
            var restricted = Assert.Single(rows, route => route.Name == "Internet only");
            Assert.Equal(RouteAction.Block, restricted.Action);
            Assert.Equal(["awg0"], restricted.Inbounds);
            Assert.True(restricted.Position < local.Position);

            var defaults = await api.GetFromJsonAsync<System.Text.Json.JsonElement>("traffic-rules/dns-defaults").ConfigureAwait(false);
            Assert.Equal(System.Text.Json.JsonValueKind.Array, defaults.GetProperty("servers").ValueKind);
            var fresh = await api.GetFromJsonAsync<TrafficRule>("traffic-rules/draft").ConfigureAwait(false);
            Assert.Equal(TrafficDnsMode.Default, fresh!.DnsMode);
            Assert.Empty(fresh.Dns);
            using var blank = await api.PostAsJsonAsync("traffic-rules", new TrafficRuleRequest("blank", [], [])).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
            using var invalidMode = await api.PostAsJsonAsync("traffic-rules", new TrafficRuleRequest("mode", ["example.test"], [], DnsMode: "unknown")).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, invalidMode.StatusCode);
            using var createdRule = await api.PostAsJsonAsync("traffic-rules", new TrafficRuleRequest("video", ["192.0.2.0/24"], ["9.9.9.9"])).ConfigureAwait(false);
            Assert.True(createdRule.IsSuccessStatusCode, await createdRule.Content.ReadAsStringAsync().ConfigureAwait(false));
            var rule = (await createdRule.Content.ReadFromJsonAsync<TrafficRule>().ConfigureAwait(false))!;
            Assert.Equal(TrafficDnsMode.Custom, rule.DnsMode);
            Assert.Equal(["9.9.9.9"], rule.Dns);
            var request = new RouteRequest("drop video", true, RouteAction.Block, "", [rule.Id], ["443"], RouteProtocol.Tcp, Clients: ["alice"], Inbounds: ["awg0"]);
            using var createdRow = await api.PostAsJsonAsync("routing-entries", request).ConfigureAwait(false);
            Assert.True(createdRow.IsSuccessStatusCode, await createdRow.Content.ReadAsStringAsync().ConfigureAwait(false));
            var row = (await createdRow.Content.ReadFromJsonAsync<RouteResponse>().ConfigureAwait(false))!;
            Assert.Equal([rule.Id], row.RuleIds);
            Assert.Equal(["alice"], row.Clients);
            Assert.Equal(["awg0"], row.Inbounds);
            Assert.Equal(["443"], row.Ports);
            using var rowJson = JsonDocument.Parse(await createdRow.Content.ReadAsStringAsync().ConfigureAwait(false));
            Assert.False(rowJson.RootElement.TryGetProperty("targets", out _));
            Assert.False(rowJson.RootElement.TryGetProperty("groups", out _));
            Assert.False(rowJson.RootElement.TryGetProperty("dns", out _));

            using var inUse = await api.DeleteAsync($"traffic-rules/{rule.Id}").ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
            using var changedRule = await api.PutAsJsonAsync($"traffic-rules/{rule.Id}", new TrafficRuleRequest("video", ["198.51.100.0/24"], ["1.1.1.1"])).ConfigureAwait(false);
            changedRule.EnsureSuccessStatusCode();
            var held = await api.GetFromJsonAsync<RouteResponse>($"routing-entries/{row.Id}").ConfigureAwait(false);
            Assert.Equal(row.Id, held!.Id);
            Assert.Equal(row.Position, held.Position);
            Assert.Equal(row.RuleIds, held.RuleIds);
            using var noRules = await api.PostAsJsonAsync("routing-entries", request with { Name = "invalid", RuleIds = [] }).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, noRules.StatusCode);
            using var unknown = await api.PostAsJsonAsync("routing-entries", request with { Name = "unknown", RuleIds = [long.MaxValue] }).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            foreach (var path in new[] { "rules", "address-groups" })
            {
                using var obsolete = await api.GetAsync(path).ConfigureAwait(false);
                Assert.Equal(HttpStatusCode.NotFound, obsolete.StatusCode);
            }

            await MoveRuleAsync(api, row).ConfigureAwait(false);

            using var deleted = await api.DeleteAsync($"routing-entries/{row.Id}").ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            using var removedRule = await api.DeleteAsync($"traffic-rules/{rule.Id}").ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.NoContent, removedRule.StatusCode);
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }
    }

    private static async Task MoveRuleAsync(HttpClient api, RouteResponse row)
    {
        var way = new OutboundRequest("spare", OutboundKind.Local, true, null, 0, null, null, null, null, null,
            0, 0, null, 0, null, null);
        using var createdWay = await api.PostAsJsonAsync("outbounds", way).ConfigureAwait(false);
        Assert.True(createdWay.IsSuccessStatusCode, await createdWay.Content.ReadAsStringAsync().ConfigureAwait(false));
        var outbound = (await createdWay.Content.ReadFromJsonAsync<OutboundResponse>().ConfigureAwait(false))!;

        var request = new BalanceRequest("pool", true, "priority", ["spare"]);
        using var createdPool = await api.PostAsJsonAsync("balancers", request).ConfigureAwait(false);
        createdPool.EnsureSuccessStatusCode();
        var pool = (await createdPool.Content.ReadFromJsonAsync<BalanceResponse>().ConfigureAwait(false))!;
        var path = $"balancers/{pool.Id}";

        using var attached = await api.PutAsJsonAsync(path, request with
        {
            Name = "pool-new",
            RuleLinks = [new(row.Id, RouteAction.Block, "", RouteAction.Out, "pool")],
        }).ConfigureAwait(false);
        Assert.True(attached.IsSuccessStatusCode, await attached.Content.ReadAsStringAsync().ConfigureAwait(false));
        var selected = (await api.GetFromJsonAsync<RouteResponse>($"routing-entries/{row.Id}").ConfigureAwait(false))!;
        Assert.Equal("pool-new", selected.Outbound);

        using var refused = await api.PutAsJsonAsync(path, request with
        {
            Name = "unsaved",
            RuleLinks = [new(row.Id, RouteAction.Out, "pool-new", RouteAction.Out, "missing")],
        }).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("pool-new", (await api.GetFromJsonAsync<BalanceResponse>(path).ConfigureAwait(false))!.Name);

        using var moved = await api.PutAsJsonAsync($"outbounds/{outbound.Id}", way with
        {
            RuleLinks = [new(row.Id, RouteAction.Out, "pool-new", RouteAction.Out, "spare")],
        }).ConfigureAwait(false);
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync().ConfigureAwait(false));
        var saved = (await api.GetFromJsonAsync<RouteResponse>($"routing-entries/{row.Id}").ConfigureAwait(false))!;
        Assert.Equal("spare", saved.Outbound);
        Assert.Equal(row.Position, saved.Position);
        Assert.Equal(row.RuleIds, saved.RuleIds);
        Assert.Equal(row.Clients, saved.Clients);
        Assert.Equal(row.Inbounds, saved.Inbounds);
        Assert.Equal(row.Ports, saved.Ports);
        Assert.Equal(["1.1.1.1"], Assert.Single(saved.Criteria).Dns);
    }
}
