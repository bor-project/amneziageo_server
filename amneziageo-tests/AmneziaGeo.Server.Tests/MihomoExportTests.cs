using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Tests;

public sealed class MihomoExportTests
{
    private const string Id = "178b30c7-63ce-4899-a4bf-41592bb615af";
    private const string PublicKey = "AQIDBAUGBwgJCgsMDQ4PEBESExQVFhcYGRobHB0eHyA";
    private const string Reality = $"security=reality&sni=site.example&pbk={PublicKey}&sid=01fe&fp=chrome&spx=";
    private const string Vless = $"vless://{Id}@[2001:db8::1]:443?{Reality}&encryption=none";
    private const string Trojan = $"trojan://{Id}@server.example:9443?{Reality}";
    private const string Xhttp = Vless + "&type=xhttp&path=%2Frpc&mode=packet-up&host=edge.example";

    [Fact]
    public void ExportsEveryTcpProtocolAndSelectsDistinctSafeNames()
    {
        const string first = Vless + "&type=tcp&flow=xtls-rprx-vision#DIRECT";
        var second = Vmess("tcp");
        const string title = "Тест 🚀 \"#\": [entry]";
        var encoded = Uri.EscapeDataString(title);
        var third = Trojan + "&type=tcp#" + encoded;
        var body = Render("mihomo", first, second, third);
        var alias = Render("clash", first, second, third);
        Assert.Equal(body, alias);
        var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(8, lines.Length);
        Assert.Equal("proxies:", lines[0]);
        Assert.Equal("proxy-groups:", lines[4]);
        Assert.Equal("rules:", lines[6]);
        Assert.Equal("  - MATCH,AmneziaGeo", lines[7]);

        var vless = Entry(lines[1]);
        var vmess = Entry(lines[2]);
        var trojan = Entry(lines[3]);
        Field(vless, "name", "DIRECT (2)");
        Field(vmess, "name", "DIRECT (3)");
        Field(trojan, "name", title);
        Field(vless, "server", "2001:db8::1");
        Field(vless, "uuid", Id);
        Field(vless, "flow", "xtls-rprx-vision");
        Field(vless, "servername", "site.example");
        Field(vmess, "type", "vmess");
        Field(vmess, "uuid", Id);
        Field(vmess, "cipher", "auto");
        var alterId = vmess["alterId"]!.GetValue<int>();
        Assert.Equal(0, alterId);
        Field(trojan, "type", "trojan");
        Field(trojan, "password", Id);
        Field(trojan, "sni", "site.example");
        Assert.Null(trojan["uuid"]);
        foreach (var proxy in new[] { vless, vmess, trojan })
        {
            Field(proxy, "network", "tcp");
            Field(proxy, "client-fingerprint", "chrome");
            var reality = proxy["reality-opts"]!;
            Field(reality, "public-key", PublicKey);
            Field(reality, "short-id", "01fe");
            var hybrid = reality["support-x25519mlkem768"]!.GetValue<bool>();
            Assert.True(hybrid);
            Assert.Null(proxy["xhttp-opts"]);
        }

        var selector = Entry(lines[5]);
        Field(selector, "type", "select");
        Field(selector, "name", "AmneziaGeo");
        var selected = selector["proxies"]!.AsArray().Select(value => value!.ToString()).ToArray();
        var expected = new[] { "DIRECT (2)", "DIRECT (3)", title };
        Assert.Equal(expected, selected);
    }

    [Fact]
    public void PreservesXhttpSettingsAndSeparateDownloadChannel()
    {
        const string extra = """
            {
              "headers":{"X-Mode":"a: #b"},
              "xPaddingBytes":"150-800",
              "xPaddingObfsMode":true,
              "noGRPCHeader":true,
              "uplinkHTTPMethod":"POST",
              "sessionIDPlacement":"header",
              "sessionIDKey":"X-Sid",
              "scMinPostsIntervalMs":25,
              "xmux":{"maxConcurrency":"2-8","hKeepAlivePeriod":-1},
              "downloadSettings":{
                "network":"xhttp","address":"cdn.example","port":8443,"security":"tls",
                "tlsSettings":{"serverName":"other.example","alpn":["h2"]},
                "xhttpSettings":{"host":"download.example","path":"/down","headers":{"X-Edge":"one"}}
              }
            }
            """;
        var encoded = Uri.EscapeDataString(extra);
        var link = Xhttp + "&alpn=h2%2Chttp%2F1.1&extra=" + encoded;
        var body = Render("mihomo", link);
        var lines = body.Split('\n');
        var proxy = Entry(lines[1]);
        Field(proxy, "network", "xhttp");
        var channel = proxy["xhttp-opts"]!;
        Field(channel, "host", "edge.example");
        Field(channel, "path", "/rpc");
        Field(channel, "mode", "packet-up");
        Field(channel, "x-padding-bytes", "150-800");
        Field(channel, "session-placement", "header");
        Field(channel, "session-key", "X-Sid");
        Field(channel, "uplink-http-method", "POST");
        Field(channel, "sc-min-posts-interval-ms", "25");
        Field(channel["headers"]!, "X-Mode", "a: #b");
        var grpc = channel["no-grpc-header"]!.GetValue<bool>();
        Assert.True(grpc);
        var reuse = channel["reuse-settings"]!;
        Field(reuse, "max-concurrency", "2-8");
        var keepAlive = reuse["h-keep-alive-period"]!.GetValue<int>();
        Assert.Equal(-1, keepAlive);
        var download = channel["download-settings"]!;
        Field(download, "server", "cdn.example");
        Field(download, "servername", "other.example");
        Field(download, "host", "download.example");
        Field(download, "path", "/down");
        Field(download["headers"]!, "X-Edge", "one");
        Field(download["reality-opts"]!, "public-key", "");
    }

    [Theory]
    [InlineData("""{"noSSEHeader":true}""")]
    [InlineData("""{"scStreamUpServerSecs":"30-60"}""")]
    [InlineData("""{"xmux":{"maxConnections":2,"maxConcurrency":3}}""")]
    [InlineData("""{"downloadSettings":{"address":"other.example","port":443,"network":"xhttp","xhttpSettings":{"xPaddingBytes":"32-80"}}}""")]
    public void RefusesUnsupportedOptionsWithoutDroppingAnyProfile(string extra)
    {
        var encoded = Uri.EscapeDataString(extra);
        var unsupported = Xhttp + "&extra=" + encoded;
        Refused(unsupported);
    }

    [Fact]
    public void RejectsIncompatibleTransportsAndCustomSpiderPath()
    {
        var vmess = Vmess("xhttp");
        Refused(vmess);
        Refused(Trojan + "&type=xhttp");
        var spider = Vless.Replace("spx=", "spx=%2Fcustom", StringComparison.Ordinal);
        Refused(spider + "&type=tcp");
    }

    private static void Refused(string unsupported)
    {
        const string valid = Vless + "&type=tcp";
        var links = new[] { valid, unsupported };
        var set = Subscription(links);
        var response = SubscriptionAnswer.RenderSet(set, "mihomo", "/feed");
        Assert.Equal(406, response.Status);
        Assert.Null(response.Body);
        var native = SubscriptionAnswer.RenderSet(set, "xray-json", "/feed");
        Assert.Equal(200, native.Status);
    }

    private static string Vmess(string network)
    {
        var profile = new
        {
            v = "2", ps = "DIRECT", id = Id, add = "vm.example", port = 443, aid = 0, scy = "auto",
            net = network, type = "none", tls = "reality", sni = "site.example", pbk = PublicKey, sid = "01fe", fp = "chrome"
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profile);
        return "vmess://" + Convert.ToBase64String(bytes);
    }

    private static SubscriptionSet Subscription(string[] links)
    {
        var id = Guid.NewGuid();
        var member = new XraySubscriptionMember(id, "Xray", links);
        var members = new[] { member };
        var subscription = new XraySubscription(members);
        return new SubscriptionSet(null, subscription);
    }

    private static string Render(string format, params string[] links)
    {
        var set = Subscription(links);
        var response = SubscriptionAnswer.RenderSet(set, format, "/feed");
        Assert.Equal(200, response.Status);
        Assert.NotNull(response.Body);
        return response.Body;
    }

    private static JsonNode Entry(string row)
    {
        Assert.StartsWith("  - ", row, StringComparison.Ordinal);
        var payload = row[4..];
        return JsonNode.Parse(payload)!;
    }

    private static void Field(JsonNode row, string key, string expected)
    {
        var value = row[key]!.GetValue<string>();
        Assert.Equal(expected, value);
    }
}
