using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;

namespace AmneziaGeo.Server.Tests;

public sealed class NativeXrayProtocolTests
{
    [Theory]
    [InlineData("vless", "tcp", "xtls-rprx-vision")]
    [InlineData("vless", "tcp", "")]
    [InlineData("vless", "xhttp", "")]
    [InlineData("vmess", "tcp", "")]
    [InlineData("vmess", "xhttp", "")]
    [InlineData("trojan", "tcp", "")]
    [InlineData("trojan", "xhttp", "")]
    public void RendersOnlyTheUsersAndTransportSettingsSupportedByTheSelectedProtocol(
        string protocol,
        string transport,
        string flow)
    {
        var state = new NativeXrayState();
        var padding = new { xPaddingBytes = "100-200" };
        var settings = JsonSerializer.SerializeToElement(padding);
        var fields = Fields() with { Protocol = protocol, Transport = transport, Flow = flow, XhttpSettings = settings };
        var validated = XrayInterfaceBuilder.Validate(fields, true, false);
        var keyed = XrayInterfaceBuilder.WithGeneratedKey(validated);
        var row = new NativeXrayInbound(1, "test", keyed, true);
        state.Inbounds.Add(row);
        var policy = new XrayClientPolicy(true, 0, 0, 0, "");
        var id = Guid.NewGuid();
        var client = new NativeXrayClient("active", id, policy, [1]);
        var disabled = policy with { Enabled = false };
        var other = Guid.NewGuid();
        var blocked = new NativeXrayClient("disabled", other, disabled, [1]);
        state.Clients.Add(client);
        state.Clients.Add(blocked);
        var body = state.Build(26711, 0);
        Assert.NotNull(body);
        using var document = JsonDocument.Parse(body);
        var inbound = document.RootElement.GetProperty("inbounds")[0];
        var actual = inbound.GetProperty("protocol").GetString();
        var stream = inbound.GetProperty("streamSettings");
        var network = stream.GetProperty("network").GetString();
        var security = stream.GetProperty("security").GetString();
        var hasHttp = stream.TryGetProperty("xhttpSettings", out _);
        var expected = transport == "tcp" ? "raw" : transport;
        var options = inbound.GetProperty("settings");
        var vless = options.TryGetProperty("decryption", out var decryption);
        var users = options.GetProperty("clients").EnumerateArray();
        var member = Assert.Single(users);
        var hasPassword = member.TryGetProperty("password", out var password);
        var hasIdentifier = member.TryGetProperty("id", out var identifier);
        var credential = hasPassword ? password.GetString() : identifier.GetString();
        var canonical = id.ToString("D");
        var actualFlow = member.TryGetProperty("flow", out var property) ? property.GetString() : "";
        var email = member.GetProperty("email").GetString();
        Assert.Equal(protocol, actual);
        Assert.Equal(expected, network);
        Assert.Equal("reality", security);
        Assert.Equal(transport == "xhttp", hasHttp);
        Assert.Equal(protocol == "vless", vless);
        if (vless)
        {
            var mode = decryption.GetString();
            Assert.Equal("none", mode);
        }
        Assert.Equal(protocol == "trojan", hasPassword);
        Assert.Equal(protocol != "trojan", hasIdentifier);
        Assert.Equal(canonical, credential);
        Assert.Equal(flow, actualFlow);
        Assert.Equal("active", email);

        var snapshot = NativeXrayInbounds.Snapshot(state, row);
        Assert.Equal(protocol, snapshot.Inbound.Protocol);
        Assert.Equal(transport, snapshot.Fields.Transport);
        Assert.NotNull(snapshot.Fields.XhttpSettings);
        Assert.Null(snapshot.Fields.PrivateKey);
    }

    [Theory]
    [InlineData("other", "xhttp", "reality", "")]
    [InlineData("vless", "ws", "reality", "")]
    [InlineData("vless", "tcp", "tls", "")]
    [InlineData("vless", "tcp", "reality", "vision")]
    [InlineData("vless", "xhttp", "reality", "xtls-rprx-vision")]
    [InlineData("vmess", "tcp", "reality", "xtls-rprx-vision")]
    [InlineData("trojan", "tcp", "reality", "xtls-rprx-vision")]
    public void RejectsUnsupportedProtocolCombinationsBeforeApplyingChanges(
        string protocol,
        string transport,
        string security,
        string flow)
    {
        var input = Fields() with { Protocol = protocol, Transport = transport, Security = security, Flow = flow };
        var rejected = Assert.Throws<XrayFailure>(() => XrayInterfaceBuilder.Validate(input, true, false));
        Assert.Equal("xray-protocol", rejected.Code);
    }

    [Fact]
    public void TheLegacyCreateRequestKeepsTheOriginalDefaults()
    {
        var request = ReadRequest("create", "");
        var created = XrayInterfaceBuilder.Validate(request.Fields!, true, false);
        Assert.Equal("vless", created.Protocol);
        Assert.Equal("xhttp", created.Transport);
        Assert.Equal("reality", created.Security);
        Assert.Empty(created.Flow);
    }

    [Theory]
    [InlineData("trojan", "tcp", "")]
    [InlineData("vmess", "tcp", "")]
    [InlineData("vless", "tcp", "xtls-rprx-vision")]
    public void LegacyEditsInheritTheProtocolBeforePreviewAndOperationSerialization(
        string protocol,
        string transport,
        string flow)
    {
        var previous = Fields() with { Protocol = protocol, Transport = transport, Flow = flow };
        var request = ReadRequest("edit", "");
        var validated = XrayInterfaceBuilder.Validate(request.Fields!, false, true, previous);
        var changes = XrayInterfaceBuilder.Changes(previous, validated);
        Assert.Contains("name", changes);
        Assert.DoesNotContain("transport", changes);
        var operation = new XrayOperation(request.Id, request.Action, request.PanelId, request.InboundId,
            "test", request.OriginalRevision, validated, null);
        var json = JsonSerializer.Serialize(operation);
        var restored = JsonSerializer.Deserialize<XrayOperation>(json);
        Assert.NotNull(restored?.Fields);
        Assert.Equal(protocol, restored.Fields.Protocol);
        Assert.Equal(transport, restored.Fields.Transport);
        Assert.Equal("reality", restored.Fields.Security);
        Assert.Equal(flow, restored.Fields.Flow);
    }

    [Fact]
    public void ExplicitEmptyFlowDisablesVisionWhileOmittedFlowKeepsIt()
    {
        var previous = Fields() with { Transport = "tcp", Flow = "xtls-rprx-vision" };
        var omitted = ReadRequest("edit", """ ,"protocol":"vless" """);
        var retained = XrayInterfaceBuilder.Validate(omitted.Fields!, false, true, previous);
        Assert.Equal("xtls-rprx-vision", retained.Flow);
        var clear = ReadRequest("edit", """ ,"flow":"" """);
        var changed = XrayInterfaceBuilder.Validate(clear.Fields!, false, true, previous);
        Assert.Equal("tcp", changed.Transport);
        Assert.Empty(changed.Flow);
        var changes = XrayInterfaceBuilder.Changes(previous, changed);
        Assert.Contains("transport", changes);
        var reset = ReadRequest("edit", """ ,"transport":"xhttp","flow":"" """);
        var switched = XrayInterfaceBuilder.Validate(reset.Fields!, false, true, previous);
        Assert.Equal("xhttp", switched.Transport);
        Assert.Empty(switched.Flow);
    }

    private static XrayInterfaceRequest ReadRequest(string action, string options)
    {
        var id = Guid.NewGuid();
        var json = $$"""
            {
                "id":"{{id}}","panelId":"local","action":"{{action}}",
                "fields":{
                    "name":"New name","listen":"127.0.0.1","port":8443,"host":"","path":"/x",
                    "mode":"auto","target":"example.org:443","serverNames":["example.org"],"shortIds":["0123"],
                    "publishedHost":"server.example.org","publishedPort":443{{options}}
                }
            }
            """;
        return JsonSerializer.Deserialize<XrayInterfaceRequest>(json, JsonSerializerOptions.Web)!;
    }

    [Fact]
    public void LegacyFieldsDefaultToVlessXhttpAndTcpEditsRetainTheHttpProfile()
    {
        const string raw = """
            {"name":"Legacy","listen":"","port":443,"host":"host.example.org","path":"/original",
             "mode":"packet-up","target":"example.org:443","serverNames":["example.org"],"shortIds":["01"],
             "publishedHost":"vpn.example.org","xhttpSettings":{"noSSEHeader":true}}
            """;
        var legacy = JsonSerializer.Deserialize<XrayInterfaceFields>(raw, JsonSerializerOptions.Web);
        Assert.NotNull(legacy);
        Assert.Equal("vless", legacy.Protocol);
        Assert.Equal("xhttp", legacy.Transport);
        Assert.Equal("reality", legacy.Security);
        Assert.Empty(legacy.Flow);
        var state = new NativeXrayState();
        var keyed = XrayInterfaceBuilder.WithGeneratedKey(legacy);
        var row = new NativeXrayInbound(1, "test", keyed, false);
        state.Inbounds.Add(row);
        var previous = NativeXrayInbounds.Snapshot(state, row);
        var edit = legacy with { Transport = "tcp", Path = "", Mode = "", XhttpSettings = null };
        var tcp = XrayInterfaceBuilder.Validate(edit, false, true, previous.Fields);
        var merged = NativeXrayInboundOptions.Validate(tcp, previous);
        var changes = XrayInterfaceBuilder.Changes(legacy, merged);
        Assert.Contains("transport", changes);
        Assert.Equal(legacy.Path, merged.Path);
        Assert.Equal(legacy.Mode, merged.Mode);
        var restored = merged with { Transport = "xhttp" };
        var config = XrayInterfaceBuilder.Create(Guid.Empty, restored);
        var header = config.StreamSettings.GetProperty("xhttpSettings").GetProperty("noSSEHeader").GetBoolean();
        Assert.True(header);
    }

    private static XrayInterfaceFields Fields() =>
        new("Test", "127.0.0.1", 8443, "", "/x", "auto", "example.org:443",
            ["example.org"], ["0123"], null, "server.example.org", 443);
}
