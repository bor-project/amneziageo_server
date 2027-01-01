using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Diagnostics;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Firewall;
using AmneziaGeo.Server.Api.Names;
using AmneziaGeo.Server.Api.Outbounds;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using AmneziaGeo.Server.Routing.Udp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayRoutingWriteTests
{
    private const string Entries = "routing-entries";
    private const string Missing = "geosite:nothing";
    private const string Original = "192.0.2.0/24";

    [Fact]
    public Task RejectsIncompatiblePostAndSwitchWithoutCommittingInlineCriteria() =>
        WithPanelAsync(async site =>
        {
            var draft = Entry("unresolved", Missing);
            using var refused = await site.Api.PostAsJsonAsync(Entries, draft).ConfigureAwait(false);
            await ConflictAsync(refused, "empty-target", "unresolved").ConfigureAwait(false);
            var proxy = ProxyEntry() with { Inbounds = ["awg0", site.Selector] };
            using var mixed = await site.Api.PostAsJsonAsync(Entries, proxy).ConfigureAwait(false);
            await ConflictAsync(mixed, "proxy-choice", "via-proxy").ConfigureAwait(false);
            var rules = await site.Bench.Rules.TableAsync(default).ConfigureAwait(false);
            var criteria = await site.Bench.Rules.ListCriteriaAsync(default).ConfigureAwait(false);
            Assert.Empty(rules);
            Assert.Empty(criteria);

            var disabled = proxy with { IsEnabled = false };
            var row = await site.CreateAsync(disabled).ConfigureAwait(false);
            var toggle = new RouteSwitchRequest(true);
            var path = $"{Entries}/{row.Id}/switch";
            using var activation = await site.Api.PostAsJsonAsync(path, toggle).ConfigureAwait(false);
            await ConflictAsync(activation, "proxy-choice", row.Name, row.Id).ConfigureAwait(false);
            var stored = await site.Bench.Rules.FindAsync(row.Id, default).ConfigureAwait(false);
            Assert.NotNull(stored);
            Assert.False(stored.IsEnabled);
            Assert.Equal(row.RuleIds, stored.RuleIds);
        });

    [Fact]
    public Task AllowsAwgOnlyAndRejectsExtendingItsProxyToXray() =>
        WithPanelAsync(async site =>
        {
            var awg = ProxyEntry() with { Inbounds = ["awg0"] };
            var row = await site.CreateAsync(awg).ConfigureAwait(false);
            var both = awg with { Inbounds = ["awg0", site.Selector] };
            var path = $"{Entries}/{row.Id}";
            using var refused = await site.Api.PutAsJsonAsync(path, both).ConfigureAwait(false);
            await ConflictAsync(refused, "proxy-choice", row.Name, row.Id).ConfigureAwait(false);
            var stored = await site.Bench.Rules.FindAsync(row.Id, default).ConfigureAwait(false);
            Assert.NotNull(stored);
            Assert.Equal(["awg0"], stored.Inbounds);
            Assert.Equal(OutboundConfig.ConfiguredProxy, stored.ProxyChoice);
        });

    [Fact]
    public Task PreservesSharedTargetsWhenTheXrayRuleWouldStopMatching() =>
        WithPanelAsync(async site =>
        {
            var group = new TrafficRuleRequest("shared", [Original], []);
            using var created = await site.Api.PostAsJsonAsync("traffic-rules", group).ConfigureAwait(false);
            created.EnsureSuccessStatusCode();
            var criterion = await created.Content.ReadFromJsonAsync<TrafficRule>().ConfigureAwait(false);
            Assert.NotNull(criterion);
            var references = new[] { criterion.Id };
            var first = new RouteRequest("awg", true, RouteAction.Block, "", references, [], RouteProtocol.Any, Inbounds: ["awg0"]);
            var second = first with { Name = "xray", Inbounds = [site.Selector] };
            var awg = await site.CreateAsync(first).ConfigureAwait(false);
            var xray = await site.CreateAsync(second).ConfigureAwait(false);
            var broken = group with { Targets = [Missing] };
            var path = $"traffic-rules/{criterion.Id}";
            using var refused = await site.Api.PutAsJsonAsync(path, broken).ConfigureAwait(false);
            await ConflictAsync(refused, "empty-target", xray.Name, xray.Id).ConfigureAwait(false);
            var rows = await site.Bench.Rules.TableAsync(default).ConfigureAwait(false);
            var ids = rows.Select(row => row.Id).ToArray();
            var expected = new[] { awg.Id, xray.Id };
            Assert.Equal(expected, ids);
            foreach (var row in rows)
            {
                Assert.Equal(references, row.RuleIds);
                Assert.Equal([Original], row.Targets);
            }
        });

    [Fact]
    public Task DisabledSynchronizationAllowsTheSameEntries() =>
        WithPanelAsync(async site =>
        {
            var draft = Entry("unresolved", Missing);
            var proxy = ProxyEntry() with { Inbounds = ["awg0", site.Selector] };
            await site.CreateAsync(draft).ConfigureAwait(false);
            await site.CreateAsync(proxy).ConfigureAwait(false);
            var rows = await site.Bench.Rules.TableAsync(default).ConfigureAwait(false);
            Assert.Equal(2, rows.Count);
            var preview = await site.PreviewAsync().ConfigureAwait(false);
            Assert.Equal("disabled", preview.SyncState);
        }, enabled: false);

    [Fact]
    public Task CancellationLeavesNoPartialRowAndReleasesTheWriteGate() =>
        WithPanelAsync(async site =>
        {
            var draft = Entry("cancelled", Original);
            site.Api.DefaultRequestHeaders.Add("X-Cancel-Write", "1");
            using var cancelled = await site.Api.PostAsJsonAsync(Entries, draft).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.RequestTimeout, cancelled.StatusCode);
            var rows = await site.Bench.Rules.TableAsync(default).ConfigureAwait(false);
            var criteria = await site.Bench.Rules.ListCriteriaAsync(default).ConfigureAwait(false);
            Assert.Empty(rows);
            Assert.Empty(criteria);
            site.Api.DefaultRequestHeaders.Remove("X-Cancel-Write");
            await site.CreateAsync(draft).ConfigureAwait(false);
        });

    [Fact]
    public Task ReportsRejectedRevisionAndClearsFailureAfterConfirmedRetry() =>
        WithPanelAsync(async site =>
        {
            var first = Entry("original", Original);
            var stale = await site.PreviewAsync().ConfigureAwait(false);
            await site.CreateAsync(first).ConfigureAwait(false);
            var obsolete = new XrayRouteApply(stale.Revision, true);
            var conflict = await Assert.ThrowsAsync<XrayFailure>(() => site.ApplyAsync(obsolete)).ConfigureAwait(false);
            Assert.Equal("xray-routing-revision", conflict.Code);
            await site.FollowAsync().ConfigureAwait(false);
            var previous = site.Core.Body;
            Assert.NotNull(previous);
            var next = Entry("added", "198.51.100.0/24");
            await site.CreateAsync(next).ConfigureAwait(false);
            var pending = await site.PreviewAsync().ConfigureAwait(false);
            Assert.Equal("pending", pending.SyncState);
            site.Core.Reject = true;
            var failure = await Assert.ThrowsAsync<XrayFailure>(site.FollowAsync).ConfigureAwait(false);
            Assert.Equal("xray-routing-unconfirmed", failure.Code);
            Assert.Equal(previous, site.Core.Body);
            var rejected = await site.PreviewAsync().ConfigureAwait(false);
            Assert.Equal("failed", rejected.SyncState);
            Assert.Equal(pending.Revision, rejected.Revision);

            site.Core.Reject = false;
            await site.FollowAsync().ConfigureAwait(false);
            var applied = await site.PreviewAsync().ConfigureAwait(false);
            Assert.Equal("applied", applied.SyncState);
            Assert.Empty(applied.Changed);
            Assert.Empty(applied.Added);
            Assert.Empty(applied.Removed);
            Assert.Contains("198.51.100.0/24", site.Core.Body);
        });

    private static RouteRequest Entry(string name, string target)
    {
        var targets = new[] { target };
        var criterion = new RouteCriterionRequest(targets, TrafficDnsMode.Default, []);
        return new RouteRequest(name, true, RouteAction.Block, "", [], [], RouteProtocol.Any, Criterion: criterion);
    }

    private static RouteRequest ProxyEntry() =>
        Entry("via-proxy", Original) with
        {
            Action = RouteAction.Out,
            Outbound = "remote",
            ProxyChoice = OutboundConfig.ConfiguredProxy
        };

    private static async Task ConflictAsync(
        HttpResponseMessage response,
        string reason,
        string name,
        long? expectedId = null)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        var error = body.GetProperty("error").GetString();
        var message = body.GetProperty("message").GetString();
        var issue = body.GetProperty("reason").GetString();
        var rule = body.GetProperty("rule").GetInt64();
        var detail = body.GetProperty("detail").GetString();
        Assert.Equal("xray-routing-incompatible", error);
        Assert.NotEmpty(message!);
        Assert.Equal(reason, issue);
        Assert.Equal(name, detail);
        if (expectedId is { } id)
        {
            Assert.Equal(id, rule);
        }
    }

    private static async Task WithPanelAsync(Func<Site, Task> test, bool enabled = true)
    {
        using var bench = new Bench();
        var awg = new ConfigEntity { Name = "awg0" };
        var remote = new OutboundEntity
        {
            Name = "remote", Kind = OutboundKind.Ws, Proxy = "wss://remote.example.org", Mark = 0xa610, Table = 310
        };
        bench.Db.Configs.Add(awg);
        bench.Db.Outbounds.Add(remote);
        await bench.Db.SaveChangesAsync().ConfigureAwait(false);
        var core = new Core();
        var app = Application(bench, core);
        await using var lifetime = app.ConfigureAwait(false);
        var store = app.Services.GetRequiredService<NativeXrayStore>();
        var state = new NativeXrayState { NextId = 2, RoutingEnabled = enabled };
        var input = new XrayInterfaceFields(
            "Test", "127.0.0.1", 8443, "", "/x", "auto", "example.org:443", ["example.org"], ["0123"], null, "server.example.org", 443);
        var fields = XrayInterfaceBuilder.WithGeneratedKey(input);
        var inbound = new NativeXrayInbound(1, "test", fields, true);
        state.Inbounds.Add(inbound);
        await store.SaveAsync(state, default).ConfigureAwait(false);
        var binding = await bench.Db.XrayInterfaces.AsNoTracking().SingleAsync().ConfigureAwait(false);
        var selector = XrayRouteBuilder.Selector(binding.Id);

        await app.StartAsync().ConfigureAwait(false);
        try
        {
            var address = app.Urls.Single() + "/api/";
            var url = new Uri(address);
            using var api = new HttpClient { BaseAddress = url };
            var site = new Site(bench, api, app.Services, core, selector);
            await test(site).ConfigureAwait(false);
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }
    }

    private static WebApplication Application(Bench bench, Core core)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var services = builder.Services;
        var retained = services.Where(one => one.ServiceType == typeof(IHostedService)).ToHashSet();
        builder.Configuration["Database:Path"] = bench.DatabasePath;
        services.AddServerDatabase(bench.DatabasePath, bench.Options);
        services.AddOutbounds(builder.Configuration);
        services.AddSingleton<UdpPorts>();
        services.AddResolver();
        services.AddFirewall();
        services.AddNames(builder.Configuration);
        services.AddAccessLog(builder.Configuration);
        services.AddSingleton(PanelDefaults.Settings);
        builder.AddXray();
        var health = new PanelHealth(string.Empty, bench.DatabasePath);
        var protection = new EphemeralDataProtectionProvider();
        services.AddSingleton(health).AddSingleton<ClientUpdateState>().AddSingleton<LocalComponents>();
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddSingleton<IXrayCoreProcess>(core);
        services.AddSingleton<IHostNetwork, Ledger>();
        services.AddSingleton<IHostCommands, Tools>();
        services.AddSingleton<IAwgDevices, Kernel>();
        var background = services.Where(one => one.ServiceType == typeof(IHostedService) && !retained.Contains(one)).ToArray();
        foreach (var descriptor in background)
        {
            services.Remove(descriptor);
        }
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            var scopes = Scopes.All.ToHashSet();
            context.Items["amneziageo.caller"] = new Principal(1, "tester", AuthScheme.Password, 1, scopes, "admin");
            if (!context.Request.Headers.ContainsKey("X-Cancel-Write"))
            {
                await next(context).ConfigureAwait(false);
                return;
            }

            var db = context.RequestServices.GetRequiredService<AppDbContext>();
            var original = context.RequestAborted;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(original);
            context.RequestAborted = cancellation.Token;
            db.SavedChanges += (_, _) => cancellation.Cancel();
            try
            {
                await next(context).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellation.IsCancellationRequested)
            {
                app.Logger.LogDebug(ex, "Cancelled the routing write");
                context.Response.StatusCode = StatusCodes.Status408RequestTimeout;
            }
            finally
            {
                context.RequestAborted = original;
            }
        });
        app.MapRules();
        return app;
    }

    private sealed record Site(Bench Bench, HttpClient Api, IServiceProvider Services, Core Core, string Selector)
    {
        internal async Task<RouteResponse> CreateAsync(RouteRequest draft)
        {
            using var response = await Api.PostAsJsonAsync(Entries, draft).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var row = await response.Content.ReadFromJsonAsync<RouteResponse>().ConfigureAwait(false);
            Assert.NotNull(row);
            return row;
        }

        internal async Task<XrayRoutePreview> PreviewAsync()
        {
            using var scope = Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<XrayRouteService>();
            return await service.PreviewAsync(true, default).ConfigureAwait(false);
        }

        internal async Task FollowAsync()
        {
            using var scope = Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<XrayRouteService>();
            await service.FollowAsync(default).ConfigureAwait(false);
        }

        internal async Task ApplyAsync(XrayRouteApply request)
        {
            using var scope = Services.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<XrayRouteService>();
            await service.ApplyAsync(request, default).ConfigureAwait(false);
        }
    }

    private sealed class Core : IXrayCoreProcess
    {
        public bool Reject { get; set; }
        public string? Body { get; private set; }
        public string State => Running ? "running" : "stopped";
        public bool Running => Body is not null;
        public int Port => 26711;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task ValidateAsync(string config, CancellationToken ct) => Task.CompletedTask;
        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) => Task.FromResult(NativeXrayUsage.Empty);

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Body = config;
            return Task.CompletedTask;
        }

        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct)
        {
            var outbound = Reject ? XrayRouteBuilder.Block : XrayRouteBuilder.Probe;
            var result = new XrayRouteResult(true, outbound, []);
            return Task.FromResult(result);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
