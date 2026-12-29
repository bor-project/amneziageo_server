using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task AdoptionKeepsTheActiveVlessStreamAndCountsOnlyNewBytes()
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var duration = TimeSpan.FromSeconds(45);
        limit.CancelAfter(duration);
        var ct = limit.Token;
        using var target = new TcpListener(IPAddress.Loopback, 0);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        using var caller = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        server.Start();
        caller.Start();
        var destination = ((IPEndPoint)target.LocalEndpoint).Port;
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var clientPort = ((IPEndPoint)caller.LocalEndpoint).Port;
        var options = new ConfigurationManager { ["Xray:Executable"] = binary };
        var native = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var core = new PersonalXrayRateTests.LocalTransport(native, destination, clientPort);
        await using var release = core.ConfigureAwait(false);
        using var bench = new Bench(configure: Register);
        var runtime = bench.Services.GetRequiredService<NativeXrayRuntime>();
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var adoption = bench.Services.GetRequiredService<PersonalAdoption>();
        server.Stop();
        caller.Stop();
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, port, ct).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var draft = new XrayConfigurationRequest(id, "live", null);
        var created = await service.CreateAsync(inbound, draft, ct).ConfigureAwait(false);
        Assert.True(created);
        var starts = core.Starts;
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, clientPort, ct).ConfigureAwait(false);
        using var outbound = socket.GetStream();
        var up = new byte[8192];
        var down = new byte[4096];
        await outbound.WriteAsync(up, ct).ConfigureAwait(false);
        using var client = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var inboundStream = client.GetStream();
        await inboundStream.ReadExactlyAsync(up, ct).ConfigureAwait(false);
        await inboundStream.WriteAsync(down, ct).ConfigureAwait(false);
        await outbound.ReadExactlyAsync(down, ct).ConfigureAwait(false);
        await MeasureAsync().ConfigureAwait(false);
        var value = id.ToString("D");
        var key = new AdoptionKey("xray", value);
        var request = new AdoptionRequest([key], OwnerName: "Owner", DeviceName: "Laptop");
        var plan = await adoption.PreviewAsync(request, ct).ConfigureAwait(false);
        var confirmed = request with { Confirmation = plan.Confirmation };
        var result = await adoption.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        Assert.Equal(starts, core.Starts);
        using (var scope = bench.Scopes.CreateScope())
        {
            var panel = scope.ServiceProvider.GetRequiredService<PersonalPanelReader>();
            var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
            var directory = await panel.ListAsync(string.Empty, ct).ConfigureAwait(false);
            var owner = Assert.Single(directory.Owners);
            var device = Assert.Single(owner.Devices);
            var assigned = Assert.Single(device.Profiles);
            var main = new PanelSelection(assigned.ServerId, assigned.Protocol, assigned.InterfaceId, 0);
            var edit = OwnerEdit(owner) with { AdoptedPriorities = [main] };
            var preview = await editor.PreviewAsync(edit, ct).ConfigureAwait(false);
            var accepted = edit with { Confirmation = preview.Confirmation };
            await editor.ApplyAsync(accepted, ct).ConfigureAwait(false);
        }

        await outbound.WriteAsync(down, ct).ConfigureAwait(false);
        await inboundStream.ReadExactlyAsync(down, ct).ConfigureAwait(false);
        await inboundStream.WriteAsync(up, ct).ConfigureAwait(false);
        await outbound.ReadExactlyAsync(up, ct).ConfigureAwait(false);
        await MeasureAsync().ConfigureAwait(false);
        await MeasureAsync().ConfigureAwait(false);
        var delta = runtime.Counters[id].Binding;
        Assert.Equal(down.Length, delta.Upload);
        Assert.Equal(up.Length, delta.Download);
        var profile = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, profile.Priority);
        var now = bench.Clock.Now;
        var reading = new PersonalMeterReading(profile.Id, result.DeviceId, null, null, profile.Generation,
            value, delta.Upload, delta.Download, now);
        await TrafficCollection.RecordAsync(bench.Db, [reading], ct).ConfigureAwait(false);
        var history = await TrafficHistory.ReadAsync(bench.Db, result.OwnerId, now, ct).ConfigureAwait(false);
        var amount = history.Amount(profile.Id);
        Assert.Equal(24576, amount.Bytes);
        var store = bench.Services.GetRequiredService<NativeXrayStore>();
        var snapshot = await store.LoadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(snapshot.Clients);
        var binding = Assert.Single(account.Bindings!.Values);
        Assert.Equal(account.Email, binding.RuntimeEmail);
        Assert.Equal(12288, account.Upload);
        Assert.Equal(12288, account.Download);
        Assert.Equal(delta, binding);
        Assert.Equal(starts, core.Starts);

        void Register(IServiceCollection services)
        {
            FeedServices(services);
            services.AddSingleton<IXrayCoreProcess>(core);
        }

        async Task MeasureAsync()
        {
            var read = new XrayChange<string>(XrayChangeState.Unknown);
            var result = await runtime.ChangeAsync(_ => read, ct).ConfigureAwait(false);
            Assert.Equal(XrayChangeState.Unknown, result.State);
        }
    }
}
