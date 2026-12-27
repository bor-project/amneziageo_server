using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Outbounds;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class XrayOutboundTests
{
    [Fact]
    public async Task TheRouteRemainsHeldUntilAnXrayProbeAnswersAndRevocationRemovesTheInterface()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var clock = new Clock(now);
        var network = new Ledger();
        var kernel = new Kernel();
        var probes = new ProbeLive();
        var runtime = new XrayProcess(network);
        using var host = new OutboundHost(network, kernel, clock, probes: probes, xray: runtime);
        var outbound = Connection() with
        {
            Address = ["169.254.1.1/32", "fd42:a6:1::1/128"], Mark = OutboundRules.FirstMark, Table = OutboundRules.FirstTable,
        };
        var connected = await host.ApplyAsync(outbound, ct).ConfigureAwait(false);
        Assert.True(connected.HasLink);
        Assert.False(connected.Carries);
        Assert.Empty(kernel.Updates);
        Assert.Contains("route xray0 42601", network.Steps);

        var missed = Assert.IsType<ProbeAttempt>(probes.Begin(outbound));
        probes.Complete(missed, ProbeOutcome.Missed, now);
        Assert.False(host.State(outbound).Carries);
        var reached = Assert.IsType<ProbeAttempt>(probes.Begin(outbound));
        probes.Complete(reached, ProbeOutcome.Reached, now);
        Assert.True(host.State(outbound).Carries);

        var replacement = outbound with { XrayCredential = "new-protected-profile" };
        Assert.False(host.State(replacement).Carries);
        var reconnect = await host.ApplyAsync(replacement, ct).ConfigureAwait(false);
        Assert.True(reconnect.HasLink);
        Assert.False(reconnect.Carries);
        var removed = replacement with { XrayAllowed = false };
        Assert.True(await host.MendAsync(removed, ct).ConfigureAwait(false));
        Assert.False(host.State(removed).Carries);
        Assert.DoesNotContain(outbound.Name, network.Links);
        Assert.DoesNotContain(outbound.Mark, network.Rules);
        Assert.True(network.Sealed);
    }

    [Fact]
    public async Task ThePairedOutboundKeepsItsIdAndFailsClosedWhenThePeerIsDisabled()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var peers = new FederationStore(bench.Db);
        var id = Guid.NewGuid();
        var now = bench.Clock.Now;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var identity = new FederationSigningIdentity(id, key.ExportPkcs8PrivateKey());
        var link = new FederationCredentials("fixture", key.ExportSubjectPublicKeyInfo());
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        Assert.True(await peers.AddPeerAsync(id, "https://issuer.example.test/",
            """[{"role":"amnezia","direction":"receive","profiles":true}]""", now, ct, link).ConfigureAwait(false));

        var raw = Link();
        var fingerprint = XrayHelloLinks.Fingerprint(raw);
        var ticket = new XrayHelloTicket(XrayHelloLinks.Purpose, "https://issuer.example.test/api/xray/hello",
            FederationSignatures.PublicKey(identity), Guid.NewGuid(), Guid.NewGuid(), fingerprint, "subscription", "credential");
        var exported = XrayHelloLinks.Append(raw, identity, ticket);
        Assert.True(OutboundEndpoints.VerifyExport(exported, id, link, signer));
        Assert.False(OutboundEndpoints.VerifyExport(exported.Replace("xhttp", "raw", StringComparison.Ordinal), id, link, signer));
        Assert.False(OutboundEndpoints.VerifyExport(exported, Guid.NewGuid(), link, signer));

        var store = new OutboundStore(bench.Db, bench.Clock);
        var own = Connection() with { XrayPeer = id, XrayPeerLink = link.LinkId };
        var result = await store.AddAsync(own, ct).ConfigureAwait(false);
        Assert.True(result.IsOk, result.Message);
        var added = result.Record!;
        var edit = added with { XrayCredential = "rotated-protected-link" };
        var changed = await store.ChangeAsync(added.Id, edit, ct).ConfigureAwait(false);
        Assert.True(changed.IsOk, changed.Message);
        Assert.Equal(added.Id, changed.Record!.Id);
        Assert.Equal(added.Mark, changed.Record.Mark);
        Assert.Equal(id, changed.Record.XrayPeer);
        Assert.True(await peers.SetEnabledAsync(id, now, false, ct).ConfigureAwait(false));
        var loaded = await store.FindAsync(added.Id, ct).ConfigureAwait(false);
        Assert.False(loaded!.XrayAllowed);
        var outbounds = await store.ListAsync(ct).ConfigureAwait(false);
        Assert.False(Assert.Single(outbounds, item => item.Id == added.Id).XrayAllowed);
        var serialized = JsonSerializer.Serialize(OutboundAnswers.Outbound(loaded, null, true));
        Assert.DoesNotContain("rotated-protected-link", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFullSignedLinkRemainsImportableWhenTheUnderlyingLinkFillsItsBudget()
    {
        var id = Guid.NewGuid();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = key.ExportPkcs8PrivateKey();
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var identity = new FederationSigningIdentity(id, privateKey);
        var peer = new FederationCredentials("fixture", publicKey);
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var start = Link() + "#";
        var raw = start.PadRight(8192, 'x');
        var fingerprint = XrayHelloLinks.Fingerprint(raw);
        var signingKey = FederationSignatures.PublicKey(identity);
        var node = Guid.NewGuid();
        var profile = Guid.NewGuid();
        var ticket = new XrayHelloTicket(XrayHelloLinks.Purpose, "https://issuer.example.test/api/xray/hello",
            signingKey, node, profile, fingerprint, "subscription", "credential");
        var exported = XrayHelloLinks.Append(raw, identity, ticket);
        var verified = OutboundEndpoints.VerifyExport(exported, id, peer, signer);
        var imported = XrayOutboundProfile.Read(exported);
        var (original, metadata) = XrayHelloLinks.Split(exported);
        Assert.True(verified);
        Assert.NotNull(imported);
        Assert.Equal(raw, original);
        Assert.NotNull(metadata);
        var oversized = exported + "x";
        var refused = XrayOutboundProfile.Read(oversized);
        Assert.Null(refused);
        var duplicate = exported.Replace("&ag-hello=", "&ag-hello=AAAA&ag-hello=", StringComparison.Ordinal);
        var ambiguous = XrayOutboundProfile.Read(duplicate);
        Assert.Null(ambiguous);
    }

    [Theory]
    [InlineData("xhttp", "h2", true)]
    [InlineData("xhttp", "h2%2Chttp%2F1.1", true)]
    [InlineData("xhttp", "http%2F1.1", false)]
    [InlineData("xhttp", "h3", false)]
    [InlineData("raw", "h2", false)]
    [InlineData("tcp", "", true)]
    public void HonorsTheProtocolsSupportedByTheRealityTransport(string transport, string alpn, bool expected)
    {
        var raw = Link();
        var type = "type=" + transport;
        var link = raw.Replace("type=xhttp", type, StringComparison.Ordinal) + "&alpn=" + alpn;
        var profile = XrayOutboundProfile.Read(link);
        Assert.Equal(expected, profile is not null);
    }

    [Theory]
    [InlineData("192.0.2.1", true)]
    [InlineData("[2001:db8::1]", true)]
    [InlineData("vpn.example.test", false)]
    public void AcceptsExplicitEmptySniOnlyWhenTheRealityFallbackSendsNoHostName(string host, bool expected)
    {
        var raw = Link();
        var link = raw.Replace("vpn.example.test", host, StringComparison.Ordinal)
            .Replace("sni=front.example.test", "sni=", StringComparison.Ordinal);
        var profile = XrayOutboundProfile.Read(link);
        Assert.Equal(expected, profile is not null);
        if (profile is not null)
        {
            var serverName = profile.Outbound["streamSettings"]!["realitySettings"]!["serverName"]!.GetValue<string>();
            Assert.Empty(serverName);
        }
    }

    [Fact]
    public void TheCoreConfigKeepsTransportSettingsAndUsesOnlyTheSelectedTun()
    {
        var raw = Link();
        var profile = XrayOutboundProfile.Read(raw);
        Assert.NotNull(profile);
        var outgoing = XrayOutboundProfile.Build(Connection(), profile);
        using var json = JsonDocument.Parse(outgoing);
        var root = json.RootElement;
        var inbound = Assert.Single(root.GetProperty("inbounds").EnumerateArray());
        Assert.Equal("tun", inbound.GetProperty("protocol").GetString());
        Assert.Equal("xray0", inbound.GetProperty("settings").GetProperty("name").GetString());
        var outbound = Assert.Single(root.GetProperty("outbounds").EnumerateArray());
        var settings = outbound.GetProperty("settings");
        Assert.Equal("vpn.example.test", settings.GetProperty("address").GetString());
        Assert.False(settings.TryGetProperty("vnext", out _));
        var stream = outbound.GetProperty("streamSettings");
        Assert.Equal("xhttp", stream.GetProperty("network").GetString());
        Assert.Equal("reality", stream.GetProperty("security").GetString());
        Assert.Equal("/edge", stream.GetProperty("xhttpSettings").GetProperty("path").GetString());
        Assert.Null(XrayOutboundProfile.Read(raw + "&type=raw"));
        Assert.Null(XrayOutboundProfile.Read(raw + "&extra=%7B%22downloadSettings%22%3A%7B%7D%7D"));
    }

    private static OutboundConfig Connection() =>
        new()
        {
            Name = "xray0", Kind = OutboundKind.Xray, Host = "vpn.example.test", Port = 443, Mtu = 1400,
            Probe = ProbeDefaults.Address, ProbeEvery = ProbeDefaults.Every, XrayCredential = "protected-profile",
        };

    private static string Link()
    {
        var credential = Guid.NewGuid();
        var password = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return $"vless://{credential:D}@vpn.example.test:443?type=xhttp&security=reality&sni=front.example.test&pbk={password}&sid=01&path=%2Fedge";
    }

    private sealed class XrayProcess : IXrayOutbound
    {
        private readonly Ledger _network;

        /// <summary>
        /// ctor
        /// </summary>
        public XrayProcess(Ledger network)
        {
            _network = network;
        }

        public Task StartAsync(OutboundConfig connection, CancellationToken ct)
        {
            _network.Links.Add(connection.Name);
            return Task.CompletedTask;
        }

        public Task StopAsync(string name, CancellationToken ct)
        {
            _network.Links.Remove(name);
            return Task.CompletedTask;
        }

        public bool IsRunning(OutboundConfig connection) => _network.Links.Contains(connection.Name);
    }
}
