using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayProfileLinkTests
{
    [Fact]
    public void NormalizesVmessAndRemovesTheTicketWithoutChangingTheOriginalBytes()
    {
        var id = Guid.NewGuid().ToString("D");
        const string extra = """{"xPaddingBytes":"128-256"}""";
        const string label = "Россия · Wi-Fi #2";
        const string ticket = "dGVzdA";
        var fields = new Dictionary<string, string>
        {
            ["v"] = "2", ["ps"] = label, ["add"] = "2001:db8::1", ["port"] = "8443",
            ["id"] = id, ["aid"] = "0", ["scy"] = "auto", ["net"] = "xhttp",
            ["type"] = "none", ["tls"] = "reality", ["sni"] = "front.example",
            ["fp"] = "chrome", ["path"] = "/path?t=a+b", ["mode"] = "auto",
            ["host"] = "alt.example", ["extra"] = extra
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields);
        var link = "vmess://" + Convert.ToBase64String(bytes);
        var signed = XrayProfileLink.WithHello(link, ticket);
        Assert.NotNull(signed);
        var normalized = XrayProfileLink.Address(signed);
        Assert.NotNull(normalized);
        Assert.Equal("vmess", normalized.Scheme);
        Assert.Equal("2001:db8::1", normalized.IdnHost);
        Assert.Equal(8443, normalized.Port);
        Assert.Equal(id, normalized.UserInfo);
        var encoded = normalized.Fragment[1..];
        var title = Uri.UnescapeDataString(encoded);
        Assert.Equal(label, title);
        var parameters = QueryHelpers.ParseQuery(normalized.Query);
        Assert.Equal("xhttp", (string?)parameters["type"]);
        Assert.Equal("none", (string?)parameters["headerType"]);
        Assert.Equal("reality", (string?)parameters["security"]);
        Assert.Equal(ticket, (string?)parameters["ag-hello"]);
        Assert.Equal(extra, (string?)parameters["extra"]);
        Assert.Equal("/path?t=a+b", (string?)parameters["path"]);
        var unsigned = XrayProfileLink.WithHello(signed, null);
        Assert.Equal(link, unsigned);
        var duplicate = XrayProfileLink.WithHello(signed, ticket);
        Assert.Null(duplicate);
    }

    [Theory]
    [InlineData("vless")]
    [InlineData("trojan")]
    public void ReadsOnlyThePublicEndpointForFederation(string scheme)
    {
        var credential = Guid.NewGuid();
        var link = $"{scheme}://{credential:D}@vpn.example:443?type=xhttp&security=reality&path=%2Fprivate#name";
        var address = FederationXrayAddress.FromLink(link);
        var expected = new FederationXrayAddress("vpn.example", 443, "xhttp", "reality");
        Assert.Equal(expected, address);
        var original = XrayProfileLink.Address(link);
        Assert.Equal(link, original?.OriginalString);
        var legacy = XraySubscriptionMember.VlessAddress(link);
        Assert.Equal(scheme == "vless", legacy is not null);
    }

    [Theory]
    [InlineData("not-base64")]
    [InlineData("e30=")]
    [InlineData("e30= ")]
    public void RejectsMalformedVmess(string input)
    {
        var link = "vmess://" + input;
        var address = XrayProfileLink.Address(link);
        Assert.Null(address);
    }

    [Theory]
    [InlineData("\"id\":\"00000000-0000-0000-0000-000000000001\"")]
    [InlineData("\"ag-hello\":\"a\",\"ag-hello\":\"b\"")]
    [InlineData("\"Ag-hello\":\"dGVzdA\"")]
    [InlineData("\"net\":\"ws\",\"NET\":\"tcp\"")]
    [InlineData("\"security\":\"tls\"")]
    [InlineData("\"host\":\"bridge\\r\\nHost:other\"")]
    public void RejectsAmbiguousVmessFields(string fields)
    {
        var id = Guid.NewGuid();
        var document = $$"""{"v":2,"id":"{{id:D}}","add":"vpn.example","port":443,{{fields}}}""";
        var bytes = Encoding.UTF8.GetBytes(document);
        var link = "vmess://" + Convert.ToBase64String(bytes);
        var address = XrayProfileLink.Address(link);
        Assert.Null(address);
        var appended = XrayProfileLink.WithHello(link, "dGVzdA");
        Assert.Null(appended);
    }
}
