using System.Diagnostics;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Geo.Files;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class SubscriptionGeoTests
{
    [Fact]
    public async Task XrayReadsThePublishedDatabasesAndDomainAttributes()
    {
        var executable = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(executable);
        Skip.IfNot(available);
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        var pair = await ProjectAsync(bench, ct).ConfigureAwait(false);
        var storage = bench.Services.GetRequiredService<DiskGeoFiles>();
        var folder = Path.Combine(storage.ArchivePath, "xray");
        Directory.CreateDirectory(folder);
        foreach (var kind in GeoKind.All)
        {
            var address = pair.Address(Settings, Origin, kind);
            var uri = new Uri(address);
            var response = await RequestAsync(bench, uri).ConfigureAwait(false);
            Assert.Equal(200, response.Response.StatusCode);
            var name = kind + ".dat";
            var path = Path.Combine(folder, name);
            var bytes = ((MemoryStream)response.Response.Body).ToArray();
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
        }

        var config = Path.Combine(folder, "config.json");
        var body = """
            {
              "outbounds":[{"protocol":"freedom","tag":"direct","settings":{}}],
              "routing":{"rules":[
                {"type":"field","ip":["geoip:ag-net"],"outboundTag":"direct"},
                {"type":"field","domain":["geosite:ag-media@cn"],"outboundTag":"direct"}
              ]}
            }
            """;
        await File.WriteAllTextAsync(config, body, ct).ConfigureAwait(false);
        var options = new ProcessStartInfo(executable!)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { "run", "-test", "-config", config }
        };
        options.Environment["XRAY_LOCATION_ASSET"] = folder;
        using var tool = Process.Start(options);
        Assert.NotNull(tool);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var duration = TimeSpan.FromSeconds(30);
        timeout.CancelAfter(duration);
        var output = tool.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = tool.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await tool.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var message = await output.ConfigureAwait(false) + await error.ConfigureAwait(false);
            Assert.True(tool.ExitCode == 0, message);
        }
        finally
        {
            if (!tool.HasExited)
            {
                tool.Kill(entireProcessTree: true);
            }
        }
    }
}

public partial class ServiceTests
{
    [Fact]
    public async Task SharedServicePortRecognizesOnlyThePublishedGeoPathUnderTheConfiguredPrefix()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: SubscriptionGeoTests.Register);
        var source = GeoBuilder.Ip(("AG-NET", ["192.0.2.0/24"]));
        await bench.GeoFiles.WriteAsync("amneziageo", source, ct).ConfigureAwait(false);
        var feeds = bench.Services.GetRequiredService<ISubscriptionGeo>();
        var pair = await feeds.ReadAsync(ct).ConfigureAwait(false);
        Assert.NotNull(pair);
        var settings = new SubscriptionSettings { Path = "/feed/private/", Domains = ["vpn.example.test"] };
        var state = new SubscriptionState { Current = settings };
        var speed = new SpeedTickets(bench.Clock);
        var desk = Desk(bench, speed, state);
        var endpoint = Endpoint(1, "awg1", 9443);
        var point = Point(endpoint);
        var origin = new Uri("https://vpn.example.test:9443");
        var link = pair.Address(settings, origin, GeoKind.Ip);
        var address = new Uri(link);
        var get = Asking("GET", address.AbsolutePath);
        get.Request.Host = new HostString("vpn.example.test", 9443);
        get.Request.Scheme = "https";
        get.Response.Body = new MemoryStream();
        var routed = desk.Takes(get, point);
        Assert.True(routed);
        await desk.AnswerAsync(get, point).ConfigureAwait(false);
        Assert.Equal(200, get.Response.StatusCode);
        var delivered = ((MemoryStream)get.Response.Body).ToArray();
        Assert.Equal(source, delivered);

        var wrongPath = address.AbsolutePath.Replace(settings.Prefix, "/sub/", StringComparison.Ordinal);
        var other = Asking("GET", wrongPath);
        var wrong = desk.Takes(other, point);
        Assert.False(wrong);
        state.Current = settings with { IsEnabled = false };
        var disabled = desk.Takes(get, point);
        Assert.False(disabled);
    }
}

#pragma warning restore xUnit1030
