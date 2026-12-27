using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Core.Crypto;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayConfigLink
{
    private static readonly string[] XhttpOptions =
    [
        "xPaddingBytes", "xPaddingObfsMode", "xPaddingKey", "xPaddingHeader", "xPaddingPlacement", "xPaddingMethod",
        "uplinkHTTPMethod", "sessionIDPlacement", "sessionIDKey", "seqPlacement", "seqKey", "uplinkDataPlacement",
        "uplinkDataKey", "noGRPCHeader", "noSSEHeader", "scMaxEachPostBytes", "scMinPostsIntervalMs", "scStreamUpServerSecs"
    ];

    internal static string? Build(XrayInterfaceSnapshot inbound, Guid credential, string address, int port, string title)
    {
        if (!inbound.Editable || credential == Guid.Empty || !ValidPublication(address, port))
        {
            return null;
        }
        var decryption = XuiJson.String(inbound.Settings, "decryption");
        if (decryption is not ("" or "none"))
        {
            return null;
        }

        var reality = XuiJson.Field(inbound.Stream, "realitySettings");
        var key = XuiJson.String(reality, "privateKey");
        if (key.Length != 43)
        {
            return null;
        }
        var bytes = WebEncoders.Base64UrlDecode(key);
        if (bytes.Length != Curve25519.KeySize)
        {
            return null;
        }
        var publicKey = Curve25519.PublicOf(bytes);
        var encoded = WebEncoders.Base64UrlEncode(publicKey);
        var settings = XuiJson.Field(reality, "settings");
        var fingerprint = XuiJson.String(settings, "fingerprint");
        var serverName = inbound.Fields.ServerNames.FirstOrDefault(name => name.Length > 0) ?? "127.0.0.1";
        var shortId = inbound.Fields.ShortIds.FirstOrDefault() ?? string.Empty;
        var extra = Options(inbound.Stream);
        var items = new Dictionary<string, string?>
        {
            ["type"] = "xhttp", ["security"] = "reality", ["encryption"] = "none",
            ["sni"] = serverName, ["fp"] = fingerprint.Length > 0 ? fingerprint : "chrome",
            ["pbk"] = encoded, ["sid"] = shortId, ["path"] = inbound.Fields.Path, ["mode"] = inbound.Fields.Mode,
            ["spx"] = XuiJson.String(settings, "spiderX"),
        };
        if (inbound.Fields.Host.Length > 0)
        {
            items["host"] = inbound.Fields.Host;
        }
        if (extra.Count > 0)
        {
            items["extra"] = extra.ToJsonString();
        }

        var portText = port.ToString(CultureInfo.InvariantCulture);
        var server = address.Trim('[', ']');
        var host = server.Contains(':') ? "[" + server + "]" : server;
        var endpoint = $"vless://{credential:D}@{host}:{portText}";
        var uri = QueryHelpers.AddQueryString(endpoint, items);
        return uri + "#" + Uri.EscapeDataString(title);
    }

    internal static bool ValidPublication(string host, int port) =>
        port is > 0 and <= 65535 && Uri.CheckHostName(host.Trim('[', ']')) != UriHostNameType.Unknown;

    private static JsonObject Options(JsonElement stream)
    {
        var config = XuiJson.Field(stream, "xhttpSettings");
        var extra = XuiJson.Field(config, "extra");
        var options = new JsonObject();
        foreach (var name in XhttpOptions)
        {
            var value = XuiJson.Field(extra, name);
            if (value.ValueKind == JsonValueKind.Undefined)
            {
                value = XuiJson.Field(config, name);
            }
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            {
                var text = value.GetRawText();
                options[name] = JsonNode.Parse(text);
            }
        }
        return options;
    }
}
