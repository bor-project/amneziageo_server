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
using AmneziaGeo.Server.Subscriptions;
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
    public void ATrojanTicketCoversTheOriginalEscapesWithoutEnteringTheCoreConfig()
    {
        var id = Guid.NewGuid();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = key.ExportPkcs8PrivateKey();
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var identity = new FederationSigningIdentity(id, privateKey);
        var peer = new FederationCredentials("fixture", publicKey);
        var signer = new FederationSignatures(NullLogger<FederationSignatures>.Instance);
        var raw = Trojan("case+A%2b%40%26ag-hello%3Ddemo") + "#test";
        var fingerprint = XrayHelloLinks.Fingerprint(raw);
        var signingKey = FederationSignatures.PublicKey(identity);
        var node = Guid.NewGuid();
        var profile = Guid.NewGuid();
        var ticket = new XrayHelloTicket(XrayHelloLinks.Purpose, "https://issuer.example.test/api/xray/hello",
            signingKey, node, profile, fingerprint, "subscription", "credential");
        var signed = XrayHelloLinks.Append(raw, identity, ticket);
        var verified = OutboundEndpoints.VerifyExport(signed, id, peer, signer);
        Assert.True(verified);
        var edited = signed.Replace("case+", "case%2B", StringComparison.Ordinal);
        var invalid = OutboundEndpoints.VerifyExport(edited, id, peer, signer);
        Assert.False(invalid);
        var (original, metadata) = XrayHelloLinks.Split(signed);
        Assert.Equal(raw, original);
        Assert.NotEmpty(metadata);
        var imported = XrayOutboundProfile.Read(signed);
        Assert.NotNull(imported);
        var connection = Connection();
        var document = XrayOutboundProfile.Build(connection, imported);
        Assert.DoesNotContain(metadata, document);
        var password = imported.Outbound["settings"]!["password"]!.GetValue<string>();
        Assert.Equal("case+A+@&ag-hello=demo", password);
        var duplicate = signed.Replace("&ag-hello=", "&ag-hello=AAAA&ag-hello=", StringComparison.Ordinal);
        var rejected = XrayOutboundProfile.Read(duplicate);
        Assert.Null(rejected);
        var malformed = signed.Replace("&ag-hello=", "&ag-hello=%", StringComparison.Ordinal);
        var refused = XrayOutboundProfile.Read(malformed);
        Assert.Null(refused);
    }

    [Theory]
    [InlineData("nonUuid+Pass:Pa55", "nonUuid+Pass:Pa55")]
    [InlineData("ABCD0123-4567-89AB-CDEF-1234567890AB", "ABCD0123-4567-89AB-CDEF-1234567890AB")]
    [InlineData("P%40%23%2B%2F%3D%3F%3A%26%25%2540", "P@#+/=?:&%%40")]
    [InlineData("%D0%9F%D0%B0%D1%80%D0%BE%D0%BB%D1%8C%20%F0%9F%94%91", "Пароль 🔑")]
    [InlineData("x%22%2C%22port%22%3A1%2C%22a%22%3A%22b", "x\",\"port\":1,\"a\":\"b")]
    public void ImportsExternalTrojanPasswordsWithoutNormalizingOrExposingThem(string encoded, string expected)
    {
        var link = Trojan(encoded);
        var address = XrayProfileLink.Address(link);
        Assert.NotNull(address);
        Assert.Equal(link, address.OriginalString);
        var shared = XrayProfileExport.Parse(address);
        Assert.NotNull(shared);
        var profile = XrayOutboundProfile.Read(link);
        Assert.NotNull(profile);
        var summary = profile.ToString();
        var proxySummary = shared.ToString();
        Assert.DoesNotContain(expected, summary);
        Assert.DoesNotContain(encoded, summary);
        Assert.DoesNotContain(expected, proxySummary);
        var endpoint = FederationXrayAddress.FromLink(link);
        var projection = new FederationXrayAddress("vpn.example.test", 443, "tcp", "reality");
        Assert.Equal(projection, endpoint);
        var connection = Connection();
        var body = XrayOutboundProfile.Build(connection, profile);
        using var document = JsonDocument.Parse(body);
        var outgoing = document.RootElement.GetProperty("outbounds").EnumerateArray();
        var outbound = Assert.Single(outgoing);
        var protocol = outbound.GetProperty("protocol").GetString();
        var settings = outbound.GetProperty("settings");
        var password = settings.GetProperty("password").GetString();
        var port = settings.GetProperty("port").GetInt32();
        var hasId = settings.TryGetProperty("id", out _);
        var extra = settings.TryGetProperty("a", out _);
        Assert.Equal("trojan", protocol);
        Assert.Equal(expected, password);
        Assert.Equal(443, port);
        Assert.False(hasId);
        Assert.False(extra);
    }

    [Theory]
    [InlineData("")]
    [InlineData("%20")]
    [InlineData("x%")]
    [InlineData("x%F")]
    [InlineData("x%gg")]
    [InlineData("x%00")]
    [InlineData("%0D%0AHost%3Abad")]
    [InlineData("x%7F")]
    [InlineData("x%C2%85")]
    [InlineData("x%E2%80%A8")]
    [InlineData("x%C3%28")]
    [InlineData("x%C0%AF")]
    [InlineData("x@bad.example")]
    [InlineData("x/bad.example")]
    [InlineData("x\\bad.example")]
    public void RejectsMalformedOrAmbiguousTrojanCredentials(string encoded)
    {
        var link = Trojan(encoded);
        var address = XrayProfileLink.Address(link);
        var profile = XrayOutboundProfile.Read(link);
        Assert.Null(address);
        Assert.Null(profile);
    }

    [Fact]
    public void NonUuidCredentialsRemainRestrictedToTrojan()
    {
        var link = Trojan("not-an-id");
        var vless = link.Replace("trojan://", "vless://", StringComparison.Ordinal);
        var profile = XrayOutboundProfile.Read(vless);
        Assert.Null(profile);
        var vmess = link.Replace("trojan://", "vmess://", StringComparison.Ordinal);
        var uri = new Uri(vmess);
        var decoded = XrayProfileExport.Parse(uri);
        Assert.Null(decoded);
    }

    private static string Trojan(string encoded)
    {
        var key = new string('A', 43);
        return $"trojan://{encoded}@vpn.example.test:443?type=tcp&security=reality&sni=front.example.test&pbk={key}&sid=01";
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
