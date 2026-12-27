using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;

namespace AmneziaGeo.Server.Tests;

public sealed class NativeXrayInboundsTests
{
    [Fact]
    public void ReopensAndEditsNativeSettingsWithoutRevealingOrReplacingTheKey()
    {
        var state = new NativeXrayState();
        var id = Guid.NewGuid();
        var tag = "ag-" + id.ToString("N");
        var fields = Fields();
        var create = new XrayOperation(id, "create", state.PanelId, null, tag, null, fields, null);
        var recorded = NativeXrayInbounds.Apply(state, create);
        var replay = NativeXrayInbounds.Apply(state, create);
        Assert.Equal(XrayChangeState.Recorded, recorded.State);
        Assert.Equal(recorded, replay);
        var restored = state.Copy();
        var row = Assert.Single(restored.Inbounds);
        var snapshot = NativeXrayInbounds.Snapshot(restored, row);
        Assert.Null(snapshot.Fields.PrivateKey);
        Assert.True(snapshot.HasPrivateKey);
        var variant = Assert.Single(snapshot.Fields.PublishedVariants!);
        var binding = Assert.Single(variant.InboundIds);
        Assert.Equal(row.Id, binding);

        var input = snapshot.Fields with
        {
            Name = "Renamed",
            PublishedHost = "renamed.example.org",
            XhttpSettings = null,
            RealitySettings = null,
            Sockopt = null,
            Sniffing = null,
            PublishedVariants = null,
            ExcludeFromSubscription = null,
            SubSortIndex = null
        };
        var desired = NativeXrayInboundOptions.Validate(input, snapshot);
        var edit = new XrayOperation(id, "edit", state.PanelId, row.Id, tag, snapshot.Revision, desired, null);
        var edited = NativeXrayInbounds.Apply(restored, edit);
        Assert.Equal(XrayChangeState.Recorded, edited.State);
        var editedRow = Assert.Single(restored.Inbounds);
        var preserved = row.Fields.PrivateKey == editedRow.Fields.PrivateKey;
        Assert.True(preserved);
        Assert.Equal(input.PublishedHost, editedRow.Fields.PublishedHost);
        var updated = NativeXrayInbounds.Snapshot(restored, editedRow);
        var hidden = updated.Data.GetProperty("excludeFromSubscription").GetBoolean();
        var sort = updated.Data.GetProperty("subSortIndex").GetInt32();
        Assert.True(hidden);
        Assert.Equal(17, sort);
        Assert.Single(updated.Fields.PublishedVariants!);
        var json = restored.Build(26711, 0, includeDisabled: true);
        Assert.NotNull(json);
        using var document = JsonDocument.Parse(json);
        var inbound = document.RootElement.GetProperty("inbounds")[0];
        var stream = inbound.GetProperty("streamSettings");
        var padding = stream.GetProperty("xhttpSettings").GetProperty("xPaddingBytes").GetString();
        var diff = stream.GetProperty("realitySettings").GetProperty("maxTimeDiff").GetInt32();
        var sniff = inbound.GetProperty("sniffing").GetProperty("enabled").GetBoolean();
        var fastOpen = stream.GetProperty("sockopt").GetProperty("tcpFastOpen").GetBoolean();
        Assert.Equal("100-200", padding);
        Assert.Equal(60000, diff);
        Assert.True(sniff);
        Assert.True(fastOpen);
    }

    [Fact]
    public void RejectsStaleEditsAndDeletionWhileMembershipSurvives()
    {
        var state = new NativeXrayState();
        var fields = Fields();
        var id = Guid.NewGuid();
        var tag = "ag-" + id.ToString("N");
        var operation = new XrayOperation(id, "create", state.PanelId, null, tag, null, fields, null);
        NativeXrayInbounds.Apply(state, operation);
        var row = Assert.Single(state.Inbounds);
        var initial = NativeXrayInbounds.Snapshot(state, row);
        var policy = new XrayClientPolicy(true, 0, 0, 0, "");
        var credential = Guid.NewGuid();
        var client = new NativeXrayClient("user", credential, policy, [row.Id]);
        state.Clients.Add(client);
        var stale = new XrayOperation(id, "switch", state.PanelId, row.Id, tag, initial.Revision, null, true);
        var change = NativeXrayInbounds.Apply(state, stale);
        Assert.Equal(XrayChangeState.Conflict, change.State);
        var attached = NativeXrayInbounds.Snapshot(state, row);
        state.Clients[0] = client with { Upload = 199 };
        var metered = NativeXrayInbounds.Snapshot(state, row);
        Assert.Equal(attached.Revision, metered.Revision);
        var delete = new XrayOperation(id, "delete", state.PanelId, row.Id, tag, metered.Revision, null, null);
        var blocked = NativeXrayInbounds.Apply(state, delete);
        Assert.Equal("xray-in-use", blocked.Code);
        Assert.Single(state.Inbounds);
    }

    [Theory]
    [InlineData("{\"privateKey\":\"invalid\"}")]
    [InlineData("{\"PrivateKey\":\"invalid\"}")]
    [InlineData("{\"target\":\"example.test:1234\"}")]
    [InlineData("{\"maxTimeDiff\":1,\"maxTimeDiff\":2}")]
    [InlineData("{\"limitFallbackUpload\":{\"privateKey\":\"invalid\"}}")]
    public void RejectsAdvancedOverridesOfManagedOptions(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        var input = Fields() with { RealitySettings = document.RootElement };
        var failure = Assert.Throws<XrayFailure>(() => NativeXrayInboundOptions.Validate(input, null));
        Assert.Equal("xray-advanced", failure.Code);
    }

    [Fact]
    public void RejectsPublicationOnAnotherInbound()
    {
        var foreign = new XrayHostGroup("server", [202], ["other.example.org"], 443, false);
        var input = Fields() with { PublishedVariants = [foreign] };
        var failure = Assert.Throws<XrayFailure>(() => NativeXrayInboundOptions.Validate(input, null));
        Assert.Equal("xray-variants", failure.Code);
    }

    [Fact]
    public void PreventsSharingPublicationIdsAcrossInboundsOnCreateAndEdit()
    {
        var state = new NativeXrayState();
        var fields = Fields();
        var id = Guid.NewGuid();
        var first = new XrayOperation(id, "create", state.PanelId, null, "first", null, fields, null);
        NativeXrayInbounds.Apply(state, first);
        var next = Guid.NewGuid();
        var duplicate = fields with { Port = 8444 };
        var second = new XrayOperation(next, "create", state.PanelId, null, "second", null, duplicate, null);
        var blocked = NativeXrayInbounds.Apply(state, second);
        Assert.Equal(XrayChangeState.Conflict, blocked.State);
        Assert.Equal("xray-variants", blocked.Code);
        Assert.Single(state.Inbounds);

        var variant = Assert.Single(fields.PublishedVariants!);
        var other = variant with { Id = "other" };
        var alternate = duplicate with { PublishedVariants = [other] };
        var create = second with { Fields = alternate };
        var accepted = NativeXrayInbounds.Apply(state, create);
        Assert.Equal(XrayChangeState.Recorded, accepted.State);
        var row = state.Inbounds[1];
        var snapshot = NativeXrayInbounds.Snapshot(state, row);
        var changed = NativeXrayInboundOptions.Validate(duplicate, snapshot);
        var edit = new XrayOperation(next, "edit", state.PanelId, row.Id, row.Tag, snapshot.Revision, changed, null);
        var conflict = NativeXrayInbounds.Apply(state, edit);
        Assert.Equal(XrayChangeState.Conflict, conflict.State);
        Assert.Equal("xray-variants", conflict.Code);
        Assert.Same(row, state.Inbounds[1]);
    }

    [Fact]
    public void ExportsAndImportsHeadersMultiplexAndSeparateDownloadChannel()
    {
        const string extra = """
            {
                "headers":{"X-Route":"mobile"},
                "xmux":{"maxConcurrency":"4-8","hKeepAlivePeriod":10},
                "serverMaxHeaderBytes":4096,
                "downloadSettings":{
                    "address":"download.example.org","port":443,"network":"xhttp","security":"tls",
                    "tlsSettings":{"serverName":"download.example.org","alpn":["h2"]},
                    "xhttpSettings":{"path":"/download","headers":{"X-Route":"return"}}
                }
            }
            """;
        using var options = JsonDocument.Parse(extra);
        var fields = Fields() with { XhttpSettings = options.RootElement };
        var valid = NativeXrayInboundOptions.Validate(fields, null);
        var row = new NativeXrayInbound(1, "local", valid, true);
        var state = new NativeXrayState();
        state.Inbounds.Add(row);
        var snapshot = NativeXrayInbounds.Snapshot(state, row);
        var credential = Guid.NewGuid();
        var link = XrayConfigLink.Build(snapshot, credential, fields.PublishedHost, 443, "Test");
        Assert.NotNull(link);
        Assert.DoesNotContain("privateKey", link);
        Assert.DoesNotContain("serverMaxHeaderBytes", link);
        var imported = XrayOutboundProfile.Read(link);
        Assert.NotNull(imported);
        var accepted = imported.Outbound["streamSettings"]!["xhttpSettings"]!["extra"]!;
        var header = accepted["headers"]!["X-Route"]!.GetValue<string>();
        var concurrency = accepted["xmux"]!["maxConcurrency"]!.GetValue<string>();
        var channel = accepted["downloadSettings"]!;
        var address = channel["address"]!.GetValue<string>();
        var downloadHeader = channel["xhttpSettings"]!["headers"]!["X-Route"]!.GetValue<string>();
        Assert.Equal("mobile", header);
        Assert.Equal("4-8", concurrency);
        Assert.Equal("download.example.org", address);
        Assert.Equal("return", downloadHeader);
        var single = valid with { Mode = "stream-one" };
        var failure = Assert.Throws<XrayFailure>(() => NativeXrayInboundOptions.Validate(single, null));
        Assert.Equal("xray-advanced", failure.Code);
    }

    [Theory]
    [InlineData("{\"headers\":{\"Authorization\":\"invalid\"}}")]
    [InlineData("{\"headers\":{\"Host\":\"invalid\"}}")]
    [InlineData("{\"headers\":{\"X-Test\":\"wrong\\nvalue\"}}")]
    [InlineData("{\"xmux\":{\"maxConnections\":true}}")]
    [InlineData("{\"downloadSettings\":{\"network\":\"xhttp\",\"port\":1234}}")]
    [InlineData("{\"downloadSettings\":{\"network\":\"xhttp\",\"address\":\"example.org\",\"port\":443,\"xhttpSettings\":{\"headers\":{\"X-Route\":\"a\"},\"extra\":{\"xmux\":{\"maxConcurrency\":2}}}}}")]
    [InlineData("{\"downloadSettings\":{\"network\":\"xhttp\",\"address\":\"example.org\",\"port\":443,\"security\":\"tls\",\"tlsSettings\":{\"allowInsecure\":true}}}")]
    [InlineData("{\"downloadSettings\":{\"network\":\"xhttp\",\"address\":\"example.org\",\"port\":443,\"security\":\"reality\",\"realitySettings\":{\"privateKey\":\"invalid\"}}}")]
    public void RejectsUnsupportedOrPrivateOptionsInBothDirections(string raw)
    {
        using var document = JsonDocument.Parse(raw);
        var fields = Fields();
        var input = fields with { XhttpSettings = document.RootElement };
        var failure = Assert.Throws<XrayFailure>(() => NativeXrayInboundOptions.Validate(input, null));
        Assert.Equal("xray-advanced", failure.Code);
        var state = new NativeXrayState();
        var row = new NativeXrayInbound(1, "local", fields, true);
        var snapshot = NativeXrayInbounds.Snapshot(state, row);
        var credential = Guid.NewGuid();
        var link = XrayConfigLink.Build(snapshot, credential, fields.PublishedHost, 443, "Test");
        Assert.NotNull(link);
        var address = link.Split('#')[0].Split("&extra=")[0];
        var escaped = Uri.EscapeDataString(raw);
        var invalid = address + "&extra=" + escaped;
        var parsed = XrayOutboundProfile.Read(invalid);
        Assert.Null(parsed);
    }

    [Fact]
    public void RefusesOversizedDirectAndAlternativeLinksBeforeApplyingAnInbound()
    {
        var headers = new Dictionary<string, string>();
        var value = new string('a', 500);
        for (var index = 0; index < 17; index++)
        {
            headers["X-Route-" + index] = value;
        }
        var transport = new { headers };
        var extras = JsonSerializer.SerializeToElement(transport);
        var direct = Fields() with { XhttpSettings = extras };
        var failure = Assert.Throws<XrayFailure>(() => NativeXrayInboundOptions.Validate(direct, null));
        Assert.Equal("xray-advanced", failure.Code);

        var longName = new string('漢', 480);
        var path = "/" + longName;
        var options = new XrayHostOptions("same", "", "", path, "", "", false, false);
        var site = new XrayHostGroup("oversized", [], ["site.example.org"], 0, false, Remark: longName, Options: options);
        var alternate = Fields() with { PublishedVariants = [site] };
        var rejected = Assert.Throws<XrayFailure>(() => NativeXrayInboundOptions.Validate(alternate, null));
        Assert.Equal("xray-advanced", rejected.Code);
    }

    private static XrayInterfaceFields Fields()
    {
        var transport = new { xPaddingBytes = "100-200" };
        var reality = new { maxTimeDiff = 60000 };
        var socket = new { tcpFastOpen = true };
        var sniff = new { enabled = true, destOverride = new[] { "tls" } };
        var variant = new XrayHostGroup("site", [], ["another.example.org:2443"], 0, false);
        var xhttpSettings = JsonSerializer.SerializeToElement(transport);
        var realitySettings = JsonSerializer.SerializeToElement(reality);
        var sniffing = JsonSerializer.SerializeToElement(sniff);
        var sockopt = JsonSerializer.SerializeToElement(socket);
        var input = new XrayInterfaceFields("Test", "127.0.0.1", 8443, "", "/x", "auto", "example.org:443",
            ["example.org"], ["0123"], null, "server.example.org", 443,
            xhttpSettings, realitySettings, sniffing, sockopt, [variant], 17, true);
        var fields = NativeXrayInboundOptions.Validate(input, null);
        return XrayInterfaceBuilder.WithGeneratedKey(fields);
    }
}
