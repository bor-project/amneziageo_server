using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Xray;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed partial class PersonalXrayProvisionerTests
{
    [Fact]
    public async Task NativeRevocationClosesOnlyTheRemovedVlessStreams()
    {
        var executable = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(executable);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var duration = TimeSpan.FromSeconds(60);
        limit.CancelAfter(duration);
        var ct = limit.Token;

        using var target = new TcpListener(IPAddress.Loopback, 0);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        listener.Start();
        var destination = ((IPEndPoint)target.LocalEndpoint).Port;
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var options = new ConfigurationManager { ["Xray:Executable"] = executable };
        var native = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var core = new RevocationCore(native, destination);
        await using var release = core.ConfigureAwait(false);
        var version = await core.VersionAsync(ct).ConfigureAwait(false);
        var supported = version is "26.12.22" or "26.12.31";
        Skip.IfNot(supported);
        using var bench = new Bench(configure: services =>
        {
            services.AddSingleton<IXrayCoreProcess>(core);
            PersonalXrayFixture.AddServices(services);
        });
        Assert.NotEqual(port, core.Port);
        listener.Stop();
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, port, ct).ConfigureAwait(false);
        var server = Guid.NewGuid();
        var phone = AddDevice(bench);
        var laptop = AddDevice(bench, phone.OwnerId);
        var left = AddProfile(bench, phone, server, inbound);
        var right = AddProfile(bench, laptop, server, inbound);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var first = Grant(left);
        var second = Grant(right);
        var service = bench.Services.GetRequiredService<PersonalXrayProvisioner>();
        await service.EnsureAsync(first, ct).ConfigureAwait(false);
        await service.EnsureAsync(second, ct).ConfigureAwait(false);
        var before = await LoadAsync(bench, ct).ConfigureAwait(false);
        var phoneId = Guid.Parse(left.BindingId!);
        var laptopId = Guid.Parse(right.BindingId!);
        var removed = before.Clients.Single(row => row.Bindings!.Values.Any(item => item.Id == phoneId));
        var retained = before.Clients.Single(row => row.Bindings!.Values.Any(item => item.Id == laptopId));
        var starts = core.Starts;

        using var phoneClient = new TcpClient();
        using var laptopClient = new TcpClient();
        await OpenAsync(phoneClient, removed.Credential).ConfigureAwait(false);
        using var phonePeer = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        await EchoAsync(phoneClient, phonePeer, true).ConfigureAwait(false);
        await OpenAsync(laptopClient, retained.Credential).ConfigureAwait(false);
        using var laptopPeer = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        await EchoAsync(laptopClient, laptopPeer, true).ConfigureAwait(false);

        left.Allowed = false;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await service.RevokeAsync(first, ct).ConfigureAwait(false);
        await AssertClosedAsync(phonePeer, ct).ConfigureAwait(false);
        await EchoAsync(laptopClient, laptopPeer, false).ConfigureAwait(false);
        await service.RevokeAsync(first, ct).ConfigureAwait(false);
        using var rejected = new TcpClient();
        await OpenAsync(rejected, removed.Credential).ConfigureAwait(false);
        await AssertClosedAsync(rejected, ct).ConfigureAwait(false);
        var pending = target.Pending();
        Assert.False(pending);
        await EchoAsync(laptopClient, laptopPeer, false).ConfigureAwait(false);
        Assert.Equal(starts, core.Starts);
        Assert.Equal(1, core.Removals);

        var runtime = bench.Services.GetRequiredService<NativeXrayRuntime>();
        var read = new XrayChange<string>(XrayChangeState.Unknown);
        var result = await runtime.ChangeAsync(_ => read, ct).ConfigureAwait(false);
        Assert.Equal(XrayChangeState.Unknown, result.State);
        var totals = runtime.Counters[laptopId].Binding;
        var expected = 3L * MessageSize;
        Assert.Equal(expected, totals.Upload);
        Assert.Equal(expected, totals.Download);

        async Task OpenAsync(TcpClient client, Guid credential)
        {
            await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            var request = new byte[26 + MessageSize];
            var id = request.AsSpan(1, 16);
            var wroteId = credential.TryWriteBytes(id, bigEndian: true, out _);
            Assert.True(wroteId);
            request[18] = 1;
            var portField = request.AsSpan(19, 2);
            var targetPort = (ushort)destination;
            BinaryPrimitives.WriteUInt16BigEndian(portField, targetPort);
            request[21] = 1;
            var address = request.AsSpan(22, 4);
            var wroteAddress = IPAddress.Loopback.TryWriteBytes(address, out _);
            Assert.True(wroteAddress);
            var stream = client.GetStream();
            await stream.WriteAsync(request, ct).ConfigureAwait(false);
        }

        async Task EchoAsync(TcpClient client, TcpClient peer, bool firstPacket)
        {
            var sender = client.GetStream();
            var receiver = peer.GetStream();
            var payload = new byte[MessageSize];
            if (!firstPacket)
            {
                Random.Shared.NextBytes(payload);
                await sender.WriteAsync(payload, ct).ConfigureAwait(false);
            }
            var buffer = new byte[MessageSize];
            await receiver.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            Assert.Equal(payload, buffer);
            await receiver.WriteAsync(buffer, ct).ConfigureAwait(false);
            if (firstPacket)
            {
                var response = new byte[2];
                await sender.ReadExactlyAsync(response, ct).ConfigureAwait(false);
                Assert.Equal(0, response[0]);
                Assert.Equal(0, response[1]);
            }
            await sender.ReadExactlyAsync(buffer, ct).ConfigureAwait(false);
            Assert.Equal(payload, buffer);
        }
    }

    private const int MessageSize = 137;

    private static async Task AssertClosedAsync(TcpClient client, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var duration = TimeSpan.FromSeconds(5);
        deadline.CancelAfter(duration);
        var stream = client.GetStream();
        var probe = new byte[1];
        var error = await Record.ExceptionAsync(async () =>
        {
            var count = await stream.ReadAsync(probe, deadline.Token).ConfigureAwait(false);
            Assert.Equal(0, count);
        }).ConfigureAwait(false);
        if (error is not null)
        {
            var failure = Assert.IsType<IOException>(error);
            var socket = Assert.IsType<SocketException>(failure.InnerException);
            Assert.Equal(SocketError.ConnectionReset, socket.SocketErrorCode);
        }
    }

    private sealed class RevocationCore : IXrayCoreProcess, IXrayUserRemover
    {
        private readonly NativeXrayCore _core;
        private readonly int _destination;

        /// <summary>
        /// ctor
        /// </summary>
        internal RevocationCore(NativeXrayCore core, int destination)
        {
            _core = core;
            _destination = destination;
        }

        internal int Starts { get; private set; }
        internal int Removals { get; private set; }
        public string State => _core.State;
        public bool Running => _core.Running;
        public int Port => _core.Port;
        public Task<string> VersionAsync(CancellationToken ct) => _core.VersionAsync(ct);
        public Task ValidateAsync(string config, CancellationToken ct) => _core.ValidateAsync(config, ct);
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) =>
            _core.TestAsync(question, ct);
        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) =>
            _core.UsageAsync(withAddresses, ct);
        public ValueTask DisposeAsync() => _core.DisposeAsync();

        public Task RemoveUserAsync(string inboundTag, string email, CancellationToken ct)
        {
            Removals++;
            var remover = (IXrayUserRemover)_core;
            return remover.RemoveUserAsync(inboundTag, email, ct);
        }

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Starts++;
            if (config is null)
            {
                return _core.RestartAsync(null, ct);
            }

            var document = JsonNode.Parse(config)!;
            var inbound = document["inbounds"]![0]!.AsObject();
            inbound.Remove("streamSettings");
            inbound.Remove("sniffing");
            var loopback = new JsonArray("127.0.0.1");
            var permit = new JsonObject { ["action"] = "allow", ["ip"] = loopback, ["port"] = $"{_destination}" };
            var firewall = new JsonArray(permit);
            document["outbounds"]![0]!["settings"] = new JsonObject { ["firewall"] = firewall };
            var local = document.ToJsonString();
            return _core.RestartAsync(local, ct);
        }
    }
}
#pragma warning restore xUnit1030
