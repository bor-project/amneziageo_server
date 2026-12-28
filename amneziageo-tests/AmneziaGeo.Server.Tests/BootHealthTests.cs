using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Diagnostics;
using AmneziaGeo.Server.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Server.Tests;

public sealed class BootHealthTests
{
    private static readonly BootStatus Risk = new("bootRisk", "7.0.0-43-generic", "7.0.0-43-generic", "7.0.0-44-generic",
        ["missingInitrd", "fallback"], ["rebuildInitrd", "updateGrub"], true, "", "");
    private static readonly BootRepair Request = new(Risk.Target, Risk.Plan);
    private static readonly BootStatus Ready = Risk with { State = "ready", Next = Risk.Target, Reasons = [], Plan = [], CanRepair = false };

    [Fact]
    public void TheContainerDoesNotUseItsOwnBootFiles()
    {
        Assert.Equal("container", BootTool.Unavailable(true, "1", _ => false));
        Assert.Equal("container", BootTool.Unavailable(true, null, file => file == "/.dockerenv"));
        Assert.Equal("container", BootTool.Unavailable(true, null, file => file == "/run/.containerenv"));
        Assert.Equal("missingTool", BootTool.Unavailable(true, null, _ => false));
        Assert.Null(BootTool.Unavailable(true, null, file => file == "/usr/local/bin/amneziageo-server"));
    }

    [Fact]
    public void OnlyKnownActionsAndKernelVersionsCanBeConfirmed()
    {
        var parsed = BootTool.Parse(JsonSerializer.Serialize(Risk, JsonSerializerOptions.Web));
        Assert.True(parsed.Confirms(Request));
        Assert.Equal(Risk.Current, parsed.Next);
        Assert.Equal(Risk.Target, parsed.Target);
        Assert.False(parsed.Confirms(Request with { Plan = ["updateGrub", "rebuildInitrd"] }));
        Assert.False(parsed.Confirms(Request with { Target = Risk.Current }));
        Assert.False((Risk with { Plan = ["reboot"] }).Confirms(Request with { Plan = ["reboot"] }));
        Assert.False((Risk with { Target = "../kernel" }).Confirms(Request with { Target = "../kernel" }));
        Assert.False((Risk with { Target = "7.0/xx" }).Confirms(Request with { Target = "7.0/xx" }));
        Assert.False((Risk with { State = "unknown" }).Confirms(Request));
        Assert.Equal("unavailable", BootTool.Parse("{}").State);
    }

    [Fact]
    public void OnlyAutomaticChecksCanReuseTheInitrdInspection()
    {
        var cached = BootTool.CheckArguments(BootCheckMode.Cached);
        var full = BootTool.CheckArguments(BootCheckMode.Full);
        Assert.Equal(["boot-check", "--cached"], cached);
        Assert.Equal(["boot-check"], full);
    }

    [Fact]
    public async Task QueuedManualRefreshBypassesTheAutomaticCheckAndCombinesConcurrentRequests()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var pending = new TaskCompletionSource<BootStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new Tool { FirstCheck = pending.Task, Status = Risk };
        var boot = new BootHealth(tool, clock, NullLogger<BootHealth>.Instance);
        var ct = CancellationToken.None;

        var automatic = boot.ReadAsync(false, ct);
        var manual = boot.ReadAsync(true, ct);
        var duplicate = boot.ReadAsync(true, ct);
        Assert.False(manual.IsCompleted);
        Assert.Equal(1, tool.Checks);
        pending.SetResult(Ready);

        var first = await automatic.ConfigureAwait(false);
        var second = await manual.ConfigureAwait(false);
        var third = await duplicate.ConfigureAwait(false);
        var next = await boot.ReadAsync(false, ct).ConfigureAwait(false);
        Assert.Equal(Ready, first);
        Assert.Equal(Risk, second);
        Assert.Equal(Risk, third);
        Assert.Equal(Risk, next);
        Assert.Equal([BootCheckMode.Cached, BootCheckMode.Full], tool.Modes);
    }

    [Fact]
    public async Task FailedCachedCheckCanBeRetriedImmediatelyWithAFullCheck()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var failure = new OperationCanceledException();
        var failed = Task.FromException<BootStatus>(failure);
        var tool = new Tool { FirstCheck = failed, Status = Ready };
        var boot = new BootHealth(tool, clock, NullLogger<BootHealth>.Instance);
        var ct = CancellationToken.None;

        var automatic = await boot.ReadAsync(false, ct).ConfigureAwait(false);
        var manual = await boot.ReadAsync(true, ct).ConfigureAwait(false);
        Assert.Equal("unavailable", automatic.State);
        Assert.Contains("timeout", automatic.Reasons);
        Assert.Equal(Ready, manual);
        Assert.Equal([BootCheckMode.Cached, BootCheckMode.Full], tool.Modes);
    }

    [Theory]
    [InlineData("ready", 120)]
    [InlineData("unknown", 60)]
    [InlineData("unavailable", 60)]
    [InlineData("bootRisk", 15)]
    [InlineData("updating", 2)]
    public async Task CacheExpiresByStateAndCombinesRepeatedRefreshes(string state, int seconds)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var tool = new Tool { Status = Ready with { State = state } };
        var boot = new BootHealth(tool, clock, NullLogger<BootHealth>.Instance);
        var ct = CancellationToken.None;
        await boot.ReadAsync(false, ct).ConfigureAwait(false);
        clock.Pass(TimeSpan.FromSeconds(seconds - 1));
        await boot.ReadAsync(false, ct).ConfigureAwait(false);
        Assert.Equal(1, tool.Checks);
        clock.Pass(TimeSpan.FromSeconds(1));
        await boot.ReadAsync(false, ct).ConfigureAwait(false);
        Assert.Equal(2, tool.Checks);
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => boot.ReadAsync(true, ct))).ConfigureAwait(false);
        Assert.All(reads, read => Assert.Equal(state, read.State));
        Assert.Equal(3, tool.Checks);
        clock.Pass(TimeSpan.FromSeconds(2));
        await boot.ReadAsync(true, ct).ConfigureAwait(false);
        Assert.Equal(4, tool.Checks);
        Assert.Equal([BootCheckMode.Cached, BootCheckMode.Cached, BootCheckMode.Full, BootCheckMode.Full], tool.Modes);
    }

    [Fact]
    public async Task RechecksUpdatesAndDoesNotRunStalePlans()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var tool = new Tool();
        var boot = new BootHealth(tool, clock, NullLogger<BootHealth>.Instance);
        var ct = CancellationToken.None;
        var reads = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => boot.ReadAsync(false, ct))).ConfigureAwait(false);
        Assert.All(reads, read => Assert.Equal("bootRisk", read.State));
        Assert.Equal(1, tool.Checks);
        tool.Status = Risk with { State = "updating", CanRepair = false };
        Assert.Equal("busy", (await boot.StartAsync(Request, "admin", ct).ConfigureAwait(false)).Error);
        tool.Status = Ready;
        Assert.Equal("updating", (await boot.ReadAsync(false, ct).ConfigureAwait(false)).State);
        clock.Pass(TimeSpan.FromSeconds(2));
        Assert.Equal("ready", (await boot.ReadAsync(false, ct).ConfigureAwait(false)).State);
        Assert.Equal("planChanged", (await boot.StartAsync(Request, "admin", ct).ConfigureAwait(false)).Error);
        Assert.Equal(0, tool.Repairs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("repository")]
    [InlineData("diskFull")]
    public async Task RepairShowsProgressBlocksConcurrentStartsAndRechecksAfterCompletion(string failure)
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var tool = new Tool();
        var boot = new BootHealth(tool, clock, NullLogger<BootHealth>.Instance);
        var ct = CancellationToken.None;
        var started = await boot.StartAsync(Request, "admin", ct).ConfigureAwait(false);
        Assert.Equal("repairing", started.Status?.State);
        Assert.Equal("rebuildInitrd", (await boot.ReadAsync(true, ct).ConfigureAwait(false)).Step);
        clock.Pass(TimeSpan.FromMinutes(31));
        Assert.Equal("timeout", (await boot.ReadAsync(false, ct).ConfigureAwait(false)).Error);
        Assert.Equal("busy", (await boot.StartAsync(Request, "admin", ct).ConfigureAwait(false)).Error);
        Assert.Equal(1, tool.Repairs);
        Assert.Equal(1, tool.Checks);

        tool.Status = failure.Length == 0 ? Ready : Risk;
        tool.Done.SetResult(failure);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var after = await boot.ReadAsync(false, ct).ConfigureAwait(false);
        while (after.State == "repairing")
        {
            await Task.Delay(5, limit.Token).ConfigureAwait(false);
            after = await boot.ReadAsync(false, ct).ConfigureAwait(false);
        }

        Assert.Equal(2, tool.Checks);
        Assert.Equal([BootCheckMode.Full, BootCheckMode.Full], tool.Modes);
        Assert.Equal(failure, after.Error);
        Assert.Equal(tool.Status.State, after.State);
        tool.Status = Ready;
        Assert.Equal(Ready, await boot.ReadAsync(true, ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task OnlyAnActiveAdministratorSessionCanApplyTheDisplayedPlan()
    {
        using var bench = new Bench();
        const string password = "long enough password";
        var ct = CancellationToken.None;
        await bench.RoleAsync("operator", Scopes.ManageAccess, Scopes.ManageUpdates).ConfigureAwait(false);
        await bench.UserAsync("operator", password, "operator").ConfigureAwait(false);
        await bench.UserAsync("root", password).ConfigureAwait(false);
        var minted = await bench.Tokens.MintAsync("ci", Roles.Admin, null, null, null, ct).ConfigureAwait(false);
        var tool = new Tool();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ITokenIssuer>(bench.Issuer);
        builder.Services.AddSingleton<TimeProvider>(bench.Clock);
        builder.Services.AddSingleton(bench.Accounts);
        builder.Services.AddSingleton(bench.Db);
        builder.Services.AddSingleton(bench.TokenStore);
        builder.Services.AddSingleton<IBootTool>(tool);
        builder.Services.AddSingleton<BootHealth>();
        await using var app = builder.Build();
        app.UseBearer();
        app.MapBoot();
        await app.StartAsync(ct).ConfigureAwait(false);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/api/host/") };

        using var denied = await client.GetAsync("boot", ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", minted.Minted!.Secret);
        await PostAsync(Request, HttpStatusCode.Forbidden).ConfigureAwait(false);
        await LoginAsync("operator").ConfigureAwait(false);
        var restricted = await client.GetFromJsonAsync<BootStatus>("boot", ct).ConfigureAwait(false);
        Assert.False(restricted!.CanRepair);
        await PostAsync(Request, HttpStatusCode.Forbidden).ConfigureAwait(false);
        var login = await LoginAsync("root").ConfigureAwait(false);
        var status = await client.GetFromJsonAsync<BootStatus>("boot?refresh=true", ct).ConfigureAwait(false);
        Assert.True(status!.CanRepair);
        Assert.Equal([BootCheckMode.Cached, BootCheckMode.Full], tool.Modes);
        Assert.Equal(Risk.Target, status.Target);
        await bench.Login.EndAsync(login.Principal!.SessionId, ct).ConfigureAwait(false);
        await PostAsync(Request, HttpStatusCode.Forbidden).ConfigureAwait(false);
        await LoginAsync("root").ConfigureAwait(false);
        await PostAsync(Request with { Plan = ["reboot"] }, HttpStatusCode.Conflict).ConfigureAwait(false);
        Assert.Equal(0, tool.Repairs);
        await PostAsync(Request, HttpStatusCode.Accepted).ConfigureAwait(false);
        await PostAsync(Request, HttpStatusCode.Conflict).ConfigureAwait(false);
        Assert.Equal(1, tool.Repairs);
        tool.Status = Ready;
        tool.Done.SetResult("");
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task<LoginResult> LoginAsync(string name)
        {
            var result = await bench.Login.PasswordAsync(name, password, null, "test", ct).ConfigureAwait(false);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Access);
            return result;
        }

        async Task PostAsync(BootRepair body, HttpStatusCode expected)
        {
            using var response = await client.PostAsJsonAsync("boot/repair", body, ct).ConfigureAwait(false);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    private sealed class Tool : IBootTool
    {
        internal BootStatus Status { get; set; } = Risk;
        internal int Repairs { get; private set; }
        internal List<BootCheckMode> Modes { get; } = [];
        internal int Checks => Modes.Count;
        internal Task<BootStatus>? FirstCheck { get; init; }
        internal TaskCompletionSource<string> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<BootStatus> CheckAsync(BootCheckMode mode)
        {
            Modes.Add(mode);
            if (Checks == 1 && FirstCheck is not null)
            {
                return FirstCheck;
            }

            return Task.FromResult(Status);
        }

        public Task<string> RepairAsync(BootStatus status, Action<string> progress)
        {
            Repairs++;
            progress(status.Plan[0]);
            return Done.Task;
        }
    }
}
