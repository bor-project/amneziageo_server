using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task ProfileAdmissionRevocationRetiresOldAccessButKeepsTheDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var invitation = await ReserveDeviceAsync(bench, owner.Id, "One", ct).ConfigureAwait(false);
        var install = NewKey();
        var phone = await RequestAsync(bench, invitation.Token, "phone", install, ct).ConfigureAwait(false);
        var device = phone.DeviceId!.Value;
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        var before = await SnapshotAsync(bench, device, ct).ConfigureAwait(false);
        var id = before.XrayProfile.ToString("D");
        var access = bench.Services.GetRequiredService<ProfileAdmission>();
        var draft = await access.SettingsAsync("personal", id, ct).ConfigureAwait(false);
        var flags = new ProfileAccessDraft(draft.Stamp, true, true);
        await access.SaveAsync("personal", id, flags, false, ct).ConfigureAwait(false);
        var initial = await access.AdmitAsync("personal", id, "phone", true, true, ct).ConfigureAwait(false);
        Assert.NotNull(initial.Secret);
        await manager.SetDeviceAsync(owner.Id, device, false, ct).ConfigureAwait(false);
        await manager.SetDeviceAsync(owner.Id, device, true, ct).ConfigureAwait(false);
        var restored = await access.ReadAsync("personal", id, ct).ConfigureAwait(false);
        Assert.True(restored.Bound);
        Assert.Null(restored.Secret);
        var other = await access.AdmitAsync("personal", id, "laptop", true, true, ct).ConfigureAwait(false);
        Assert.Equal("device-mismatch", other.Error);
        var current = await access.AdmitAsync("personal", id, "phone", true, true, ct).ConfigureAwait(false);
        Assert.NotNull(current.Secret);
        Assert.NotEqual(initial.Secret, current.Secret);
    }

    [Fact]
    public async Task ProfileAdmissionClosesRealVlessTrafficOnUnbindAndAllowsTheNewDevice()
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var duration = TimeSpan.FromSeconds(60);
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
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        server.Stop();
        caller.Stop();
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, port, ct).ConfigureAwait(false);
        var profile = Guid.NewGuid();
        var draft = new XrayConfigurationRequest(profile, "live", null);
        var created = await service.CreateAsync(inbound, draft, ct).ConfigureAwait(false);
        Assert.True(created);
        var id = profile.ToString("D");
        var settings = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        var restricted = new ProfileAccessDraft(settings.Stamp, true, false);
        var store = bench.Services.GetRequiredService<NativeXrayStore>();
        var snapshot = await store.LoadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(snapshot.Clients);
        core.CallerCredential = account.Credential;
        await admission.SaveAsync("xray", id, restricted, false, ct).ConfigureAwait(false);
        await RefusedAsync().ConfigureAwait(false);
        core.CallerCredential = null;
        var phone = await admission.AdmitAsync("xray", id, "phone", false, true, ct).ConfigureAwait(false);
        Assert.NotNull(phone.Secret);
        using var sender = new TcpClient();
        using var connected = await ConnectedAsync(sender).ConfigureAwait(false);
        var bound = await admission.SettingsAsync("xray", id, ct).ConfigureAwait(false);
        var unbind = new ProfileAccessDraft(bound.Stamp, null, null);
        core.CallerCredential = XrayAdmissionMap.Credential(phone.Secret);
        await admission.SaveAsync("xray", id, unbind, true, ct).ConfigureAwait(false);
        var buffer = new byte[1];
        var closed = await connected.GetStream().ReadAsync(buffer, ct).ConfigureAwait(false);
        Assert.Equal(0, closed);
        await RefusedAsync().ConfigureAwait(false);
        core.CallerCredential = null;
        var tablet = await admission.AdmitAsync("xray", id, "tablet", false, true, ct).ConfigureAwait(false);
        Assert.NotNull(tablet.Secret);
        Assert.NotEqual(phone.Secret, tablet.Secret);
        using var next = new TcpClient();
        using var replacement = await ConnectedAsync(next).ConfigureAwait(false);

        void Register(IServiceCollection services)
        {
            FeedServices(services);
            services.AddSingleton<IXrayCoreProcess>(core);
            services.AddScoped<ProfileAdmissionSync>();
        }

        async Task<TcpClient> ConnectedAsync(TcpClient socket)
        {
            await socket.ConnectAsync(IPAddress.Loopback, clientPort, ct).ConfigureAwait(false);
            var stream = socket.GetStream();
            var payload = new byte[] { 17, 25, 4 };
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            var connection = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            var received = new byte[payload.Length];
            await connection.GetStream().ReadExactlyAsync(received, ct).ConfigureAwait(false);
            Assert.Equal(payload, received);
            return connection;
        }

        async Task RefusedAsync()
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync(IPAddress.Loopback, clientPort, ct).ConfigureAwait(false);
            using var stream = socket.GetStream();
            var payload = new byte[] { 11, 12, 13 };
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            using var duration = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timeout = TimeSpan.FromMilliseconds(850);
            duration.CancelAfter(timeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using var unexpected = await target.AcceptTcpClientAsync(duration.Token).ConfigureAwait(false);
            }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }
}

#pragma warning restore xUnit1030
