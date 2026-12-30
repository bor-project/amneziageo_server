using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

[Collection("Xray personal devices")]
public sealed class PersonalXrayRateTests
{
    private const string Host = "127.0.0.1";

    [Theory]
    [InlineData("vless")]
    [InlineData("vmess")]
    [InlineData("trojan")]
    public async Task IsolatesUsageAndAppliesLimitsToLiveStreamsOfOneBinding(string protocol)
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var limit = TimeSpan.FromSeconds(60);
        timeout.CancelAfter(limit);
        var ct = timeout.Token;

        using var target = Reserve();
        using var first = Reserve();
        using var second = Reserve();
        using var caller = Reserve();
        using var neighbor = Reserve();
        var destination = Port(target);
        var endpoint = new IPEndPoint(IPAddress.Loopback, destination);
        using var udpServer = new UdpClient(endpoint);
        var firstPort = Port(first);
        var secondPort = Port(second);
        var clientPort = Port(caller);
        var otherPort = Port(neighbor);
        var options = new ConfigurationManager { ["Xray:Executable"] = binary };
        var native = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        var core = new LocalTransport(native, destination, clientPort, otherPort);
        await using var release = core.ConfigureAwait(false);
        using var bench = new Bench(configure: Register);
        var runtime = bench.Services.GetRequiredService<NativeXrayRuntime>();
        var governor = (IXrayTrafficLimits)runtime;
        var api = core.Port;
        Assert.NotEqual(firstPort, api);
        first.Stop();
        second.Stop();
        caller.Stop();
        neighbor.Stop();
        var one = await PersonalXrayFixture.AddInboundAsync(bench, firstPort, ct, protocol).ConfigureAwait(false);
        var two = await PersonalXrayFixture.AddInboundAsync(bench, secondPort, ct).ConfigureAwait(false);
        var owner = new PersonalOwnerEntity { Name = "home", Revision = 1 };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity { OwnerId = owner.Id, Name = "tablet", HardwareHash = "hash", Allowed = true };
        bench.Db.PersonalDevices.Add(device);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var main = Guid.NewGuid();
        var backup = Guid.NewGuid();
        await service.EnsurePersonalAsync(one, main, device.Id, "first", ct).ConfigureAwait(false);
        await service.EnsurePersonalAsync(two, backup, device.Id, "second", ct).ConfigureAwait(false);
        var state = await runtime.ReadAsync(ct).ConfigureAwait(false);
        var user = Assert.Single(state.Clients);
        var tag = state.Inbounds.Single(row => row.Fields.Port == firstPort).Tag;
        var question = new XrayRouteQuestion(tag, Host, true, destination, "tcp", user.Email);
        var changed = await runtime.ChangeAsync<string>(AddRoute, ct).ConfigureAwait(false);
        Assert.Equal(XrayChangeState.Recorded, changed.State);

        var snapshot = new Dictionary<Guid, ProfileRate>();
        var normal = core.Starts;
        await UpdateAsync().ConfigureAwait(false);
        Assert.Equal(normal, core.Starts);
        snapshot[main] = new ProfileRate(false, 262144, 131072);
        if (protocol != "vless")
        {
            snapshot[backup] = ProfileRate.Unlimited;
        }
        await UpdateAsync().ConfigureAwait(false);
        var started = core.Starts;
        Assert.True(started > normal);
        var answer = await runtime.TestAsync(state.PanelId, question, ct).ConfigureAwait(false);
        Assert.Equal("selected", answer.Outbound);

        using var sendingClient = new TcpClient();
        await sendingClient.ConnectAsync(IPAddress.Loopback, clientPort, ct).ConfigureAwait(false);
        using var sending = sendingClient.GetStream();
        var up = new byte[32768];
        var down = new byte[16384];
        var watch = Stopwatch.StartNew();
        await sending.WriteAsync(up, ct).ConfigureAwait(false);
        using var received = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var server = received.GetStream();
        await server.ReadExactlyAsync(up, ct).ConfigureAwait(false);
        var uploadLimited = watch.ElapsedMilliseconds >= 750;
        Assert.True(uploadLimited, "upload exceeded the assigned speed");
        watch.Restart();
        await server.WriteAsync(down, ct).ConfigureAwait(false);
        await sending.ReadExactlyAsync(down, ct).ConfigureAwait(false);
        var downloadLimited = watch.ElapsedMilliseconds >= 750;
        Assert.True(downloadLimited, "download exceeded the assigned speed");

        using var otherClient = new TcpClient();
        await otherClient.ConnectAsync(IPAddress.Loopback, otherPort, ct).ConfigureAwait(false);
        using var other = otherClient.GetStream();
        var shortMessage = new byte[137];
        await other.WriteAsync(shortMessage, ct).ConfigureAwait(false);
        using var next = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var adjacent = next.GetStream();
        await adjacent.ReadExactlyAsync(shortMessage, ct).ConfigureAwait(false);
        await adjacent.WriteAsync(shortMessage, ct).ConfigureAwait(false);
        await other.ReadExactlyAsync(shortMessage, ct).ConfigureAwait(false);

        await MeasureAsync().ConfigureAwait(false);
        await MeasureAsync().ConfigureAwait(false);
        var readings = runtime.Counters;
        Assert.Equal(2, readings.Count);
        Assert.Equal(up.Length, readings[main].Binding.Upload);
        Assert.Equal(down.Length, readings[main].Binding.Download);
        Assert.Equal(shortMessage.Length, readings[backup].Binding.Upload);
        Assert.Equal(shortMessage.Length, readings[backup].Binding.Download);
        var measured = await runtime.ReadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(measured.Clients);
        var uploaded = up.Length + shortMessage.Length;
        var downloaded = down.Length + shortMessage.Length;
        Assert.Equal(uploaded, account.Upload);
        Assert.Equal(downloaded, account.Download);

        snapshot[main] = new ProfileRate(true, 0, 0);
        await UpdateAsync().ConfigureAwait(false);
        var eof = await server.ReadAsync(shortMessage, ct).ConfigureAwait(false);
        Assert.Equal(0, eof);
        await other.WriteAsync(shortMessage, ct).ConfigureAwait(false);
        await adjacent.ReadExactlyAsync(shortMessage, ct).ConfigureAwait(false);
        snapshot[main] = ProfileRate.Unlimited;
        await UpdateAsync().ConfigureAwait(false);
        using var reopenedClient = new TcpClient();
        await reopenedClient.ConnectAsync(IPAddress.Loopback, clientPort, ct).ConfigureAwait(false);
        using var reopened = reopenedClient.GetStream();
        await reopened.WriteAsync(shortMessage, ct).ConfigureAwait(false);
        using var newServer = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var resumed = newServer.GetStream();
        await resumed.ReadExactlyAsync(shortMessage, ct).ConfigureAwait(false);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(IPAddress.Loopback, clientPort);
        var ping = new byte[] { 117, 100, 112 };
        await udp.SendAsync(ping, ct).ConfigureAwait(false);
        var datagram = await udpServer.ReceiveAsync(ct).ConfigureAwait(false);
        Assert.Equal(ping, datagram.Buffer);
        await udpServer.SendAsync(datagram.Buffer, datagram.RemoteEndPoint, ct).ConfigureAwait(false);
        var pong = await udp.ReceiveAsync(ct).ConfigureAwait(false);
        Assert.Equal(ping, pong.Buffer);
        Assert.Equal(started, core.Starts);
        snapshot.Clear();
        await UpdateAsync().ConfigureAwait(false);
        Assert.True(core.Starts > started);
        Assert.False(core.HasRelay);

        void Register(IServiceCollection services)
        {
            services.AddSingleton<IXrayCoreProcess>(core);
            PersonalXrayFixture.AddServices(services);
        }

        XrayChange<string> AddRoute(NativeXrayState current)
        {
            var users = new JsonArray();
            var pattern = XrayRouteBuilder.Pattern(user.Email);
            users.Add(pattern);
            var rule = new JsonObject
            {
                ["type"] = "field", ["user"] = users, ["inboundTag"] = new JsonArray(tag),
                ["network"] = "tcp", ["outboundTag"] = "selected"
            };
            var selected = new JsonObject { ["protocol"] = "freedom", ["tag"] = "selected" };
            current.Template["outbounds"]!.AsArray().Add(selected);
            current.Template["routing"]!["rules"]!.AsArray().Add(rule);
            return new XrayChange<string>(XrayChangeState.Recorded, "selected");
        }

        async Task UpdateAsync()
        {
            var applied = await governor.ApplyAsync(snapshot, ct).ConfigureAwait(false);
            Assert.True(applied);
        }

        async Task MeasureAsync()
        {
            var read = new XrayChange<string>(XrayChangeState.Unknown);
            var result = await runtime.ChangeAsync(_ => read, ct).ConfigureAwait(false);
            Assert.Equal(XrayChangeState.Unknown, result.State);
        }
    }

    private static TcpListener Reserve()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    internal sealed class LocalTransport : IXrayCoreProcess
    {
        private readonly NativeXrayCore _core;
        private readonly int _target;
        private readonly int[] _callers;

        /// <summary>
        /// ctor
        /// </summary>
        internal LocalTransport(NativeXrayCore core, int target, params int[] callers)
        {
            _core = core;
            _target = target;
            _callers = callers;
        }

        internal int Starts { get; private set; }
        internal Guid? CallerCredential { get; set; }
        internal bool HasRelay { get; private set; }
        public string State => _core.State;
        public bool Running => _core.Running;
        public int Port => _core.Port;
        public Task<string> VersionAsync(CancellationToken ct) => _core.VersionAsync(ct);
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) =>
            _core.TestAsync(question, ct);
        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) =>
            _core.UsageAsync(withAddresses, ct);
        public ValueTask DisposeAsync() => _core.DisposeAsync();
        public Task ValidateAsync(string config, CancellationToken ct) => _core.ValidateAsync(config, ct);

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Starts++;
            var document = config is null ? null : Connect(config);
            return _core.RestartAsync(document, ct);
        }

        private string Connect(string config)
        {
            var document = JsonNode.Parse(config)!;
            var incoming = document["inbounds"]!.AsArray();
            var outgoing = document["outbounds"]!.AsArray();
            var rules = document["routing"]!["rules"]!.AsArray();
            var sources = incoming.OfType<JsonObject>().Where(item => item["streamSettings"] is not null).ToArray();
            HasRelay = sources.Length != incoming.Count;
            foreach (var exit in outgoing.Where(item => XrayRouteBuilder.Property(item, "protocol") == "freedom"))
            {
                var permit = new JsonObject { ["action"] = "allow", ["ip"] = new JsonArray(Host), ["port"] = $"{_target}" };
                exit!["settings"] = new JsonObject { ["firewall"] = new JsonArray(permit) };
            }

            for (var index = 0; index < sources.Length; index++)
            {
                var source = sources[index];
                if (source["settings"]?["clients"] is not JsonArray clients ||
                    clients.Count == 0 && CallerCredential is null)
                {
                    continue;
                }
                source.Remove("streamSettings");
                source.Remove("sniffing");
                var label = "caller-" + index;
                var tag = label + "-out";
                var caller = new JsonObject
                {
                    ["tag"] = label, ["listen"] = Host, ["port"] = _callers[index], ["protocol"] = "dokodemo-door",
                    ["settings"] = new JsonObject { ["address"] = Host, ["port"] = _target, ["network"] = "tcp,udp" }
                };
                var route = new JsonObject { ["type"] = "field", ["inboundTag"] = new JsonArray(label), ["outboundTag"] = tag };
                var protocol = XrayRouteBuilder.Property(source, "protocol");
                var key = protocol == "trojan" ? "password" : "id";
                var callerKey = CallerCredential is { } supplied ? JsonValue.Create(supplied) : clients[0]![key]!.DeepClone();
                var settings = new JsonObject
                {
                    ["address"] = Host, ["port"] = source["port"]!.DeepClone(),
                    [key] = callerKey
                };
                if (protocol == "vless")
                {
                    settings["encryption"] = "none";
                }
                if (protocol == "vmess")
                {
                    settings["security"] = "auto";
                }
                var request = new JsonObject { ["protocol"] = protocol, ["tag"] = tag, ["settings"] = settings };
                incoming.Add(caller);
                outgoing.Add(request);
                rules.Insert(0, route);
            }
            return document.ToJsonString();
        }
    }
}
