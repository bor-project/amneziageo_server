using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Subscriptions;

public sealed record XrayProxy(string Host, int Port, string Transport, JsonObject Outbound)
{
    public override string ToString() => $"{Host}:{Port} ({Transport})";
}

public static class XrayProfileExport
{
    internal static string? Render(IEnumerable<string> links, string format)
    {
        var addresses = new List<Uri>();
        var documents = new JsonArray();
        foreach (var link in links.Distinct(StringComparer.Ordinal))
        {
            var uri = XrayProfileLink.Address(link);
            if (uri is null)
            {
                return null;
            }
            addresses.Add(uri);
            if (format != "xray-json")
            {
                continue;
            }

            if (Parse(uri) is not { } profile)
            {
                return null;
            }
            var label = uri.Fragment.Length > 1 ? uri.Fragment[1..] : string.Empty;
            var title = label.Length > 0 ? Uri.UnescapeDataString(label) : profile.Host;
            profile.Outbound["tag"] = "proxy";
            var outbounds = new JsonArray(profile.Outbound);
            var document = new JsonObject { ["remarks"] = title, ["outbounds"] = outbounds };
            documents.Add(document);
        }
        if (addresses.Count == 0)
        {
            return null;
        }
        return format switch
        {
            "xray-json" => documents.ToJsonString(),
            "clash" or "mihomo" => MihomoExport.Render(addresses),
            _ => null
        };
    }

    public static XrayProxy? Parse(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("vless" or "vmess" or "trojan")
            || uri.Port is < 1 or > 65535 || uri.HostNameType == UriHostNameType.Unknown
            || uri.AbsolutePath != "/" || XrayProfileLink.Credential(uri) is not { } credential)
        {
            return null;
        }

        var query = QueryHelpers.ParseQuery(uri.Query);
        if (query.Values.Any(values => values.Count != 1) || query.Keys.Any(key => !Supported(key, uri.Scheme)))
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
            || flow.Length > 0 && uri.Scheme != "vless"
            || uri.Scheme == "vmess" && (Value("aid") is not ("" or "0") || Value("scy") is not ("" or "auto" or "aes-128-gcm" or "chacha20-poly1305"))
            || flow is not ("" or "xtls-rprx-vision") || transport == "xhttp" && flow.Length != 0
            || Value("headerType") is not ("" or "none")
            || transport != "xhttp" && Value("extra").Length > 0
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
            var channel = new JsonObject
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

                channel["extra"] = accepted;
            }

            stream["xhttpSettings"] = channel;
        }

        var host = uri.IdnHost.Trim('[', ']');
        var settings = new JsonObject { ["address"] = host, ["port"] = uri.Port };
        if (uri.Scheme == "trojan")
        {
            settings["password"] = credential;
        }
        else
        {
            settings["id"] = credential;
            if (uri.Scheme == "vless")
            {
                settings["encryption"] = "none";
                settings["flow"] = flow;
            }
            else
            {
                var cipher = Value("scy");
                settings["security"] = cipher.Length == 0 ? "auto" : cipher;
            }
        }
        var outbound = new JsonObject
        {
            ["protocol"] = uri.Scheme,
            ["settings"] = settings,
            ["streamSettings"] = stream
        };
        return new XrayProxy(host, uri.Port, transport, outbound);

        string Value(string key) => query.TryGetValue(key, out var item) ? item.ToString() : "";
    }

    private static bool Supported(string key, string scheme) => key switch
    {
        "type" or "security" or "sni" or "pbk" or "sid" or "spx" or "fp" or "alpn" or "headerType" => true,
        "encryption" or "flow" => scheme == "vless",
        "aid" or "scy" => scheme == "vmess",
        "path" or "mode" or "host" or "extra" => true,
        _ => false
    };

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
        catch (JsonException ex)
        {
            System.Diagnostics.Trace.TraceWarning("{0}", ex);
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
