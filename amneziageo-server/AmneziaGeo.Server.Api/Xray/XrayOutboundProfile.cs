using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayOutboundProfile(string Host, int Port, string Transport, JsonObject Outbound)
{
    internal static XrayOutboundProfile? Read(string? link)
    {
        if (link is null)
        {
            return null;
        }

        var (source, _) = XrayHelloLinks.Split(link);
        var uri = XraySubscriptionMember.VlessAddress(source);
        if (uri is null || uri.AbsolutePath != "/" || !Guid.TryParseExact(uri.UserInfo, "D", out var credential))
        {
            return null;
        }

        var query = QueryHelpers.ParseQuery(uri.Query);
        if (query.ContainsKey(XrayHelloLinks.Parameter) || query.Values.Any(values => values.Count != 1))
        {
            return null;
        }

        var transport = Value("type");
        var security = Value("security");
        var encryption = Value("encryption");
        var flow = Value("flow");
        var serverName = Value("sni");
        var emptySni = query.ContainsKey("sni") && serverName.Length == 0
            && uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;
        var alpn = Value("alpn");
        var shortId = Value("sid");
        var password = Value("pbk");
        var fingerprint = Value("fp");
        var path = Value("path");
        var mode = Value("mode");
        var spider = Value("spx");
        var hostHeader = Value("host");
        if (transport is not ("xhttp" or "tcp" or "raw") || security != "reality" || encryption is not ("" or "none")
            || flow is not ("" or "xtls-rprx-vision") || transport == "xhttp" && flow.Length != 0
            || transport != "xhttp" && Value("headerType") is not ("" or "none")
            || !Clean(serverName, 253) || !emptySni && Uri.CheckHostName(serverName) == UriHostNameType.Unknown
            || !SupportsAlpn(transport, alpn)
            || shortId.Length > 16 || shortId.Length % 2 != 0 || !shortId.All(char.IsAsciiHexDigit)
            || password.Length != 43 || !Base64Url.IsValid(password)
            || !Clean(fingerprint, 32) || !Clean(path, 1024) || !Clean(spider, 1024) || !Clean(hostHeader, 253)
            || transport == "xhttp" && (mode is not ("" or "auto" or "packet-up" or "stream-up" or "stream-one")
                || path.Length > 0 && !path.StartsWith('/')))
        {
            return null;
        }

        var reality = new JsonObject
        {
            ["serverName"] = serverName,
            ["fingerprint"] = fingerprint.Length > 0 ? fingerprint : "chrome",
            ["password"] = password,
            ["shortId"] = shortId,
            ["spiderX"] = spider,
        };
        var stream = new JsonObject
        {
            ["network"] = transport == "tcp" ? "raw" : transport,
            ["security"] = security,
            ["realitySettings"] = reality,
        };
        if (transport == "xhttp")
        {
            var extra = Value("extra");
            var settings = new JsonObject
            {
                ["path"] = path.Length > 0 ? path : "/",
                ["mode"] = mode.Length > 0 ? mode : "auto",
                ["host"] = hostHeader,
            };
            if (extra.Length > 0)
            {
                var accepted = ReadExtra(extra, mode);
                if (accepted is null)
                {
                    return null;
                }

                settings["extra"] = accepted;
            }

            stream["xhttpSettings"] = settings;
        }

        var host = uri.IdnHost.Trim('[', ']');
        var vless = new JsonObject
        {
            ["address"] = host,
            ["port"] = uri.Port,
            ["id"] = credential.ToString("D"),
            ["encryption"] = "none",
            ["flow"] = flow,
        };
        var outbound = new JsonObject
        {
            ["protocol"] = "vless",
            ["settings"] = vless,
            ["streamSettings"] = stream,
        };
        return new XrayOutboundProfile(host, uri.Port, transport, outbound);

        string Value(string key) => query.TryGetValue(key, out var item) ? item.ToString() : "";
    }

    internal static string Build(OutboundConfig connection, XrayOutboundProfile profile)
    {
        var tun = new JsonObject { ["name"] = connection.Name, ["mtu"] = connection.Mtu };
        var inbound = new JsonObject { ["protocol"] = "tun", ["tag"] = "tunnel", ["settings"] = tun };
        var outbound = profile.Outbound.DeepClone();
        var document = new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "none" },
            ["inbounds"] = new JsonArray(inbound),
            ["outbounds"] = new JsonArray(outbound),
        };
        return document.ToJsonString();
    }

    private static JsonObject? ReadExtra(string raw, string mode)
    {
        if (raw.Length > 8192)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            return XrayHttpOptions.Valid(document.RootElement, mode) ? JsonNode.Parse(raw) as JsonObject : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool SupportsAlpn(string transport, string alpn)
    {
        if (alpn.Length == 0)
        {
            return true;
        }

        var protocols = alpn.Split(',', StringSplitOptions.TrimEntries);
        return transport == "xhttp" && protocols.Contains("h2", StringComparer.Ordinal);
    }

    private static bool Clean(string value, int length) =>
        value.Length <= length && !value.Any(char.IsControl) && !value.Any(char.IsWhiteSpace);
}
