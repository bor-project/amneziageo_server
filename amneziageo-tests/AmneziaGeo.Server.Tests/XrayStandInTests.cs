using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

[Collection("Xray DNS")]
public sealed class XrayStandInTests
{
    private const string Host = "127.0.0.1";
    private const string Name = "vpn.example.test";
    private const string Input = "test-in";

    [Fact]
    public async Task RepeatedShutdownReleasesTheRelayOnce()
    {
        var clock = TimeProvider.System;
        var book = new StandInBook(clock);
        var options = new ConfigurationManager();
        var core = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        await using var release = core.ConfigureAwait(false);
        var state = new DnsState();
        var ledger = new Ledger();
        var sets = new DnsSets(ledger);
        using var dns = new XrayDnsAdapter(sets, state, clock, NullLogger<XrayDnsAdapter>.Instance);
        var signal = new XrayRouteSignal();
        using var names = new XrayStandIns(book, dns, core, options, clock, signal);
        using var relay = new XrayStandInRelay(names, NullLogger.Instance, core.TestAsync);

        relay.Dispose();
        relay.Dispose();
    }

    [Fact]
    public void ExpiredOrForeignAnswersHaveNoDestination()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var map = new DnsStandIns(clock, XrayStandIns.Range);
        var lifetime = TimeSpan.FromSeconds(5);
        var missing = IPAddress.Parse("198.19.128.7");
        var unknown = map.Find(missing, "first:");
        Assert.Null(unknown);
        var address = map.Take(Name, [IPAddress.Loopback], out _, "first:route", lifetime);
        var second = map.Take(Name, [IPAddress.Loopback], out _, "second:route", lifetime);
        Assert.NotEqual(address, second);
        var foreign = map.Find(address, "second:");
        Assert.Null(foreign);
        var target = map.Find(address, "first:");
        Assert.Equal(Name, target?.Name);
        clock.Pass(lifetime);
        var stale = map.Find(address, "first:");
        Assert.Null(stale);
    }

    [Fact]
    public async Task PublishesOnlyConfirmedAssignmentsForTheSelectedTemplate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var db = bench.Db;
        var template = new ClientTemplate { Name = "routes", StandIns = true, Entries = ["domain:example.test"] };
        var created = await bench.Templates.AddAsync(template, ct).ConfigureAwait(false);
        var templateId = created.Record!.Id;
        var endpoint = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var owner = new PersonalOwnerEntity { Name = "owner", TemplateId = templateId, Revision = 1 };
        db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity
        {
            OwnerId = owner.Id, Name = "phone", HardwareHash = "phone", InstallationHash = "installed", Allowed = true
        };
        db.PersonalDevices.Add(device);
        var binding = Guid.NewGuid();
        var profile = new PersonalProfileEntity
        {
            DeviceId = device.Id, ServerId = Guid.NewGuid(), InterfaceId = endpoint.ToString("D"),
            Protocol = AccessProtocol.Xray, Generation = 1, Allowed = true, BindingId = binding.ToString("D"),
            PendingAction = AssignmentAction.Create
        };
        db.PersonalProfiles.Add(profile);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        await service.EnsurePersonalAsync(endpoint, binding, device.Id, "first", ct).ConfigureAwait(false);
        var account = await db.XrayClients.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var book = new StandInBook(bench.Clock);
        await book.RefreshAsync(bench.Services, ct).ConfigureAwait(false);
        var state = new DnsState();
        var ledger = new Ledger();
        var sets = new DnsSets(ledger);
        using var dns = new XrayDnsAdapter(sets, state, bench.Clock, NullLogger<XrayDnsAdapter>.Instance);
        var core = bench.Services.GetRequiredService<IXrayCoreProcess>();
        var options = new ConfigurationManager();
        var signal = new XrayRouteSignal();
        using var names = new XrayStandIns(book, dns, core, options, bench.Clock, signal);
        var input = new XrayRouteInbound(endpoint, Input, Input);
        var client = new XrayRouteUser(account.Id, account.Name, account.ProviderEmail, [endpoint]);
        var waiting = await names.ProfilesAsync(db, [input], [client], ct).ConfigureAwait(false);
        Assert.Empty(waiting);
        profile.PendingAction = AssignmentAction.Keep;
        profile.Provisioned = true;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var active = await names.ProfilesAsync(db, [input], [client], ct).ConfigureAwait(false);
        var selected = Assert.Single(active);
        Assert.Equal(binding, selected.Id);
        Assert.Equal(templateId, selected.Template);
        var alias = NativeXrayBinding.EmailFor(binding);
        Assert.Equal(alias, selected.Email);
        device.Revoked = true;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var revoked = await names.ProfilesAsync(db, [input], [client], ct).ConfigureAwait(false);
        Assert.Empty(revoked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolvesAndRestoresAnAuthenticatedDestinationThroughXray(bool tcp)
    {
        var binary = Environment.GetEnvironmentVariable("XRAY_TEST_EXECUTABLE");
        var available = File.Exists(binary);
        Skip.IfNot(available);
        var stop = TestContext.Current.CancellationToken;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var wait = TimeSpan.FromSeconds(40);
        timeout.CancelAfter(wait);
        var ct = timeout.Token;

        using var bench = new Bench();
        var template = new ClientTemplate { Name = "names", StandIns = true, Entries = ["domain:example.test"] };
        var created = await bench.Templates.AddAsync(template, ct).ConfigureAwait(false);
        var book = new StandInBook(bench.Clock);
        await book.RefreshAsync(bench.Services, ct).ConfigureAwait(false);
        var templateId = created.Record!.Id;
        var matcher = book.ForTemplate(templateId);
        Assert.NotNull(matcher);
        var account = Guid.NewGuid();
        var endpoint = Guid.NewGuid();
        var profile = Guid.NewGuid();
        var email = NativeXrayBinding.EmailFor(profile);
        var member = new XrayStandInProfile(profile, templateId, account, endpoint, Input, email, matcher);
        var otherId = Guid.NewGuid();
        var otherEmail = NativeXrayBinding.EmailFor(otherId);
        var other = member with { Id = otherId, Email = otherEmail };
        var options = new ConfigurationManager { ["Xray:Executable"] = binary };
        var core = new NativeXrayCore(options, NullLogger<NativeXrayCore>.Instance);
        await using var release = core.ConfigureAwait(false);
        var state = new DnsState();
        var ledger = new Ledger();
        var sets = new DnsSets(ledger);
        using var dns = new XrayDnsAdapter(sets, state, bench.Clock, NullLogger<XrayDnsAdapter>.Instance);
        var signal = new XrayRouteSignal();
        using var names = new XrayStandIns(book, dns, core, options, bench.Clock, signal);
        using var bridge = new XrayStandInRelay(names, NullLogger.Instance, core.TestAsync);
        var answerWith = Host;
        var upstream = new DnsServer(RespondAsync);
        await using var disposal = upstream.ConfigureAwait(false);
        var local = new[] { IPAddress.Loopback };
        upstream.Start(local, 0);
        var server = $"{Host}:{upstream.Port}";
        var files = new MemoryGeoFiles();
        var index = GeoIndex.Load([], files);
        var selector = XrayRouteBuilder.Selector(endpoint);
        var client = XrayRouteBuilder.Selector(account);
        var clients = new HashSet<string> { client };
        var direct = new RouteRule
        {
            Name = "Direct", Id = 1, Position = 1, Action = RouteAction.Direct, Dns = [server],
            Inbounds = [selector], Clients = [client], Targets = ["domain:example.test"]
        };
        var block = new RouteRule
        {
            Name = "Block", Id = 2, Position = 2, Action = RouteAction.Block, Targets = ["127.0.0.1/32"]
        };
        var fallback = new RouteRule
        {
            Name = "Default", Id = 3, Position = 3, Action = RouteAction.Direct, Dns = [server]
        };
        var selected = new OutboundConfig { Name = "selected", Mark = 0xa601 };
        var named = new RouteRule
        {
            Name = "Selected", Id = 4, Outbound = selected.Name, Targets = ["domain:example.test"],
            Ports = ["443"], Protocol = RouteProtocol.Tcp, Criteria = [new TrafficRule { Id = 5, Name = "By port", Targets = ["domain:example.test"], DnsMode = TrafficDnsMode.Skip }]
        };
        var torrent = new RouteRule { Name = "BitTorrent", Id = 6, Action = RouteAction.Block, Protocol = RouteProtocol.BitTorrent };
        var rules = new[] { torrent, named, direct, block, fallback };
        var plan = RoutePlan.Build(rules, [selected], index, [selector], DnsDefaults.Fresh, clientSelectors: clients);
        var eligible = XrayStandIns.Supported(plan, member);
        Assert.True(eligible);
        var source = named with { SourcePorts = ["10000"] };
        var scoped = RoutePlan.Build([source], [selected], index, [selector], DnsDefaults.Fresh, clientSelectors: clients);
        var unsupported = XrayStandIns.Supported(scoped, member);
        Assert.False(unsupported);
        var directed = torrent with { Action = RouteAction.Direct };
        var detected = RoutePlan.Build([directed], [selected], index, [selector], DnsDefaults.Fresh, clientSelectors: clients);
        var canRedirect = XrayStandIns.Supported(detected, member);
        Assert.False(canRedirect);
        var resolver = dns.Endpoint;
        dns.Publish(resolver, plan, clients);
        var entry = new XrayRouteInbound(endpoint, Input, Input);
        var user = new XrayRouteUser(account, "client", email, [endpoint]);
        var initial = new NativeXrayState();
        var change = XrayRouteBuilder.Build(initial.Template, plan, [entry], [user], true, resolver, true, [member, other]);
        Assert.Empty(change.Issues);
        using var inbound = Listener();
        using var target = Listener();
        var destination = Port(target);
        var port = Port(inbound);
        var point = new IPEndPoint(IPAddress.Loopback, destination);
        using var udp = new UdpClient(point);
        var key = Guid.NewGuid();
        var neighbor = Guid.NewGuid();
        var document = change.Template;
        var firstMember = new JsonObject { ["id"] = key.ToString("D"), ["email"] = email };
        var secondMember = new JsonObject { ["id"] = neighbor.ToString("D"), ["email"] = otherEmail };
        var members = new JsonArray(firstMember, secondMember);
        var subject = new JsonObject
        {
            ["protocol"] = "vless", ["tag"] = Input, ["listen"] = Host, ["port"] = port,
            ["settings"] = new JsonObject { ["decryption"] = "none", ["clients"] = members },
            ["sniffing"] = new JsonObject
            {
                ["enabled"] = true, ["destOverride"] = new JsonArray("http", "tls"), ["routeOnly"] = true
            }
        };
        document["inbounds"] = new JsonArray(subject);
        document["api"] = new JsonObject
        {
            ["tag"] = "api", ["listen"] = $"{Host}:{core.Port}",
            ["services"] = new JsonArray("StatsService", "RoutingService")
        };
        document["stats"] = new JsonObject();
        var directRoute = document["outbounds"]!.AsArray().Single(item =>
            XrayRouteBuilder.Property(item, "tag") == XrayRouteBuilder.Direct)!;
        var allow = new JsonObject { ["action"] = "allow", ["ip"] = new JsonArray(Host), ["port"] = $"{destination}" };
        directRoute["settings"]!["firewall"] = new JsonArray(allow);
        var raw = document.ToJsonString();
        var body = bridge.Build(raw);
        var repeated = bridge.Build(raw);
        Assert.Equal(body, repeated);
        inbound.Stop();
        await core.ValidateAsync(body, ct).ConfigureAwait(false);
        await core.RestartAsync(body, ct).ConfigureAwait(false);
        names.Publish(plan, [member, other]);
        var ready = names.Available(profile, templateId);
        Assert.True(ready);
        var query = DnsBuilder.Question(18, Name);
        var payload = Frame(query);
        var primary = ExchangeAsync(key, port, XrayStandIns.ResolverAddress, 53, tcp, payload, ct);
        var secondary = ExchangeAsync(neighbor, port, XrayStandIns.ResolverAddress, 53, tcp, payload, ct);
        var replies = await Task.WhenAll(primary, secondary).ConfigureAwait(false);
        var packet = replies[0].AsSpan(2);
        var dnsAnswer = DnsMessage.Read(packet);
        Assert.NotNull(dnsAnswer);
        Assert.Equal(0, dnsAnswer.Code);
        var address = Assert.Single(dnsAnswer.Addresses);
        var reserved = IPNetwork.Parse(XrayStandIns.Range);
        var synthetic = reserved.Contains(address);
        Assert.True(synthetic);
        var otherTarget = names.Destination(otherId, address, destination, tcp);
        Assert.Null(otherTarget);
        var restored = names.Destination(profile, address, destination, tcp);
        Assert.NotNull(restored);
        Assert.Equal(Host, restored.Host);
        Assert.Equal(Name, restored.Domain);
        var chosen = await core.TestAsync(restored, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Direct, chosen.Outbound);
        var https = restored with { Port = 443, Network = "tcp" };
        var routed = await core.TestAsync(https, ct).ConfigureAwait(false);
        var mark = XrayRouteBuilder.MarkTag(selected.Mark);
        Assert.Equal(mark, routed.Outbound);
        var unknown = restored with { Domain = "outside.invalid" };
        var denied = await core.TestAsync(unknown, ct).ConfigureAwait(false);
        Assert.Equal(XrayRouteBuilder.Block, denied.Outbound);

        await core.RestartAsync(body, ct).ConfigureAwait(false);
        var afterRestart = names.Available(profile, templateId);
        Assert.True(afterRestart);
        var request = new byte[] { 1, 2, 3, 4, 5 };
        var buffer = tcp ? request : Frame(request);
        var exchange = ExchangeAsync(key, port, address, destination, tcp, buffer, ct);
        if (tcp)
        {
            using var accepted = await target.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            using var remote = accepted.GetStream();
            var received = new byte[request.Length];
            await remote.ReadExactlyAsync(received, ct).ConfigureAwait(false);
            Assert.Equal(request, received);
            await remote.WriteAsync(received, ct).ConfigureAwait(false);
        }
        else
        {
            var received = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            Assert.Equal(request, received.Buffer);
            await udp.SendAsync(received.Buffer, received.RemoteEndPoint, ct).ConfigureAwait(false);
        }

        var reply = await exchange.ConfigureAwait(false);
        Assert.Equal(buffer, reply);
        var ordinary = DnsBuilder.Question(19, "outside.invalid");
        var plain = Frame(ordinary);
        var ordinaryReply = await ExchangeAsync(key, port, XrayStandIns.ResolverAddress, 53, tcp, plain, ct)
            .ConfigureAwait(false);
        var publicPacket = ordinaryReply.AsSpan(2);
        var publicAnswer = DnsMessage.Read(publicPacket);
        Assert.NotNull(publicAnswer);
        var original = Assert.Single(publicAnswer.Addresses);
        Assert.Equal(IPAddress.Loopback, original);
        var v6 = DnsBuilder.Question(20, Name, DnsRecordType.Aaaa);
        var v6Reply = await names.AnswerAsync(profile, v6, tcp, ct).ConfigureAwait(false);
        var ipv6 = DnsMessage.Read(v6Reply);
        Assert.NotNull(ipv6);
        Assert.Empty(ipv6.Addresses);
        var neighborReply = replies[1].AsSpan(2);
        var otherAnswer = DnsMessage.Read(neighborReply);
        Assert.NotNull(otherAnswer);
        var second = Assert.Single(otherAnswer.Addresses);
        Assert.NotEqual(address, second);
        var foreign = names.Destination(profile, second, destination, tcp);
        Assert.Null(foreign);
        var afterExpiry = TimeSpan.FromSeconds(301);
        bench.Clock.Pass(afterExpiry);
        var expired = names.Destination(profile, address, destination, tcp);
        Assert.Null(expired);
        answerWith = "";
        var outage = await names.AnswerAsync(profile, query, tcp, ct).ConfigureAwait(false);
        var failed = DnsMessage.Read(outage);
        Assert.NotNull(failed);
        Assert.Equal(DnsMessage.ServerFailure, failed.Code);
        var stale = names.Destination(profile, address, destination, tcp);
        Assert.Null(stale);
        answerWith = "127.0.0.2";
        var changed = await names.AnswerAsync(profile, query, tcp, ct).ConfigureAwait(false);
        var update = DnsMessage.Read(changed);
        Assert.NotNull(update);
        var current = Assert.Single(update.Addresses);
        Assert.Equal(address, current);
        var resolved = names.Destination(profile, address, destination, tcp);
        Assert.Equal(answerWith, resolved?.Host);
        names.Publish(plan, [other]);
        var revoked = names.Destination(profile, address, destination, tcp);
        Assert.Null(revoked);
        var active = names.Available(profile, templateId);
        Assert.False(active);
        names.Publish(plan, [member, other]);
        var oldAddress = names.Destination(profile, address, destination, tcp);
        Assert.Null(oldAddress);
        var restoredAnswer = await names.AnswerAsync(profile, query, tcp, ct).ConfigureAwait(false);
        var replacement = DnsMessage.Read(restoredAnswer);
        Assert.NotNull(replacement);
        var freshAddress = Assert.Single(replacement.Addresses);
        var fresh = names.Destination(profile, freshAddress, destination, tcp);
        Assert.Equal(answerWith, fresh?.Host);

        Task<byte[]?> RespondAsync(
            ReadOnlyMemory<byte> packet,
            bool stream,
            IPAddress? from,
            CancellationToken stopToken)
        {
            var request = DnsMessage.Read(packet.Span)!;
            if (answerWith.Length == 0)
            {
                var reply = DnsMessage.Refusal(packet.Span, DnsMessage.ServerFailure);
                return Task.FromResult<byte[]?>(reply);
            }
            var host = request.Type == DnsRecordType.A ? answerWith : "::1";
            var record = new Told(request.Question, request.Type, 300, host);
            var result = DnsBuilder.Answer(request.Id, request.Question, request.Type, record);
            return Task.FromResult<byte[]?>(result);
        }
    }

    private static TcpListener Listener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static byte[] Frame(byte[] message)
    {
        var result = new byte[message.Length + 2];
        var length = (ushort)message.Length;
        BinaryPrimitives.WriteUInt16BigEndian(result, length);
        message.CopyTo(result, 2);
        return result;
    }

    private static async Task<byte[]> ExchangeAsync(
        Guid key,
        int port,
        IPAddress target,
        int destination,
        bool tcp,
        byte[] payload,
        CancellationToken ct)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
        using var stream = client.GetStream();
        var request = new byte[26 + payload.Length];
        var credential = request.AsSpan(1);
        key.TryWriteBytes(credential, bigEndian: true, out _);
        request[18] = (byte)(tcp ? 1 : 2);
        var number = (ushort)destination;
        var portField = request.AsSpan(19);
        BinaryPrimitives.WriteUInt16BigEndian(portField, number);
        request[21] = 1;
        var address = request.AsSpan(22);
        target.TryWriteBytes(address, out _);
        payload.CopyTo(request, 26);
        await stream.WriteAsync(request, ct).ConfigureAwait(false);
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        Assert.Equal(0, header[0]);
        Assert.Equal(0, header[1]);
        if (destination == 53)
        {
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header);
            var answer = new byte[length];
            await stream.ReadExactlyAsync(answer, ct).ConfigureAwait(false);
            return Frame(answer);
        }
        var result = new byte[payload.Length];
        await stream.ReadExactlyAsync(result, ct).ConfigureAwait(false);
        return result;
    }
}
