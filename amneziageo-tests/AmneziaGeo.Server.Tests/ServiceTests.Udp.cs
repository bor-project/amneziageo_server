using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Proxy;
using AmneziaGeo.Server.Routing.Udp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public partial class ServiceTests
{
    [Fact]
    public async Task MissingKernelSupportRejectsOnlyActiveAwgChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var registrations = new ServiceCollection();
        var proxies = new TransportProxyStore(bench.Db);
        registrations.AddSingleton(bench.Configs);
        registrations.AddSingleton(proxies);
        await using var container = registrations.BuildServiceProvider();
        var scopes = container.GetRequiredService<IServiceScopeFactory>();
        var devices = new UnavailableDevices();
        var network = new Ledger();
        using var ports = new UdpPorts();
        await using var udp = new SharedUdpHost(ports, network, devices, NullLogger<SharedUdpHost>.Instance);
        var runner = new Fronts(string.Empty);
        var fronts = new ProxyHost(network, runner);
        var clock = new SpeedTickets(bench.Clock);
        var desk = Desk(bench, clock, fronts: fronts);
        var share = new ServiceShare();
        var web = new WebOptions();
        await using var server = new ServiceServer(
            scopes, desk, fronts, web, PanelDefaults.Settings, share, NullLogger<ServiceServer>.Instance, udp: udp);
        var fresh = ConfigDefaults.Fresh("awg1");
        var active = fresh with { Host = "vpn.example.net", IsEnabled = true };
        var refusal = await server.CheckUdpAsync(ct, active).ConfigureAwait(false);
        Assert.Equal("awg-check-failed", refusal?.Error);
        var inactive = active with { IsEnabled = false };
        var accepted = await server.CheckUdpAsync(ct, inactive).ConfigureAwait(false);
        Assert.Null(accepted);
    }

    private sealed class UnavailableDevices : IAwgDevices
    {
        public AwgDevice? Find(string name) => throw new NetlinkException("Unavailable family");
        public IReadOnlyList<string> Names() => [];
        public IReadOnlyList<AwgDevice> List() => [];
        public void Apply(AwgUpdate update) => throw new InvalidOperationException();
    }
}
