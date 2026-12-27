using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Subscriptions;

internal static class MihomoExport
{
    private const string Group = "AmneziaGeo";

    internal static string? Render(IReadOnlyList<Uri> addresses)
    {
        if (addresses.Count == 0)
        {
            return null;
        }

        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Group, "GLOBAL", "DIRECT", "REJECT", "REJECT-DROP", "PASS", "COMPATIBLE", "DNS-OUT"
        };
        var labels = new List<string>(addresses.Count);
        var document = new StringBuilder("proxies:\n");
        foreach (var address in addresses)
        {
            var profile = XrayProfileExport.Parse(address);
            if (profile is null)
            {
                return null;
            }
            var name = UniqueName(address, reserved);
            var proxy = Proxy(address, profile, name);
            if (proxy is null)
            {
                return null;
            }
            labels.Add(name);
            var entry = Literal(proxy);
            document.Append("  - ").Append(entry).Append('\n');
        }

        var selector = new { name = Group, type = "select", proxies = labels };
        var group = Literal(selector);
        document.Append("proxy-groups:\n  - ").Append(group).Append("\nrules:\n  - MATCH,").Append(Group).Append('\n');
        return document.ToString();
    }

    private static string UniqueName(Uri address, HashSet<string> reserved)
    {
        var encoded = address.Fragment.Length > 1 ? address.Fragment[1..] : "";
        var text = Uri.UnescapeDataString(encoded);
        var printable = text.Where(ch => !char.IsControl(ch) && ch is not ('\u2028' or '\u2029'));
        var label = string.Concat(printable).Trim();
        var original = label.Length > 0 ? label : address.IdnHost;
        var name = original;
        var suffix = 2;
        while (!reserved.Add(name))
        {
            name = $"{original} ({suffix++})";
        }
        return name;
    }

    private static string Literal(object value)
    {
        var json = JsonSerializer.Serialize(value);
        return Regex.Replace(json, @"\\\\|\\uD[89AB][A-F0-9]{2}\\uD[C-F][A-F0-9]{2}", DecodePair);

        static string DecodePair(Match match)
        {
            if (match.Length == 2)
            {
                return match.Value;
            }
            var quoted = "\"" + match.Value + "\"";
            return JsonSerializer.Deserialize<string>(quoted)!;
        }
    }

    private static JsonObject? Proxy(Uri address, XrayProxy profile, string name)
    {
        var query = QueryHelpers.ParseQuery(address.Query);
        var xhttp = profile.Transport == "xhttp";
        if (!xhttp && query.Any(entry => entry.Key is ("path" or "mode" or "host") && entry.Value.ToString().Length != 0))
        {
            return null;
        }
        var spider = query.GetValueOrDefault("spx").ToString();
        var header = query.GetValueOrDefault("headerType").ToString();
        if (xhttp && address.Scheme != "vless" || spider is not ("" or "/") || header is not ("" or "none"))
        {
            return null;
        }

        var settings = profile.Outbound["settings"]!;
        var stream = profile.Outbound["streamSettings"]!;
        var reality = stream["realitySettings"]!;
        var proxy = new JsonObject
        {
            ["name"] = name,
            ["type"] = address.Scheme,
            ["server"] = profile.Host,
            ["port"] = profile.Port,
            ["udp"] = true,
            ["network"] = xhttp ? "xhttp" : "tcp",
            ["client-fingerprint"] = reality["fingerprint"]!.ToString(),
            ["reality-opts"] = new JsonObject
            {
                ["public-key"] = reality["password"]!.ToString(),
                ["support-x25519mlkem768"] = true,
                ["short-id"] = reality["shortId"]!.ToString()
            }
        };
        var alpn = query.GetValueOrDefault("alpn").ToString();
        if (alpn.Length > 0)
        {
            var protocols = alpn.Split(',', StringSplitOptions.TrimEntries);
            if (protocols.Any(protocol => protocol is not ("h2" or "http/1.1")))
            {
                return null;
            }
            proxy["alpn"] = JsonSerializer.SerializeToNode(protocols);
        }
        var serverName = reality["serverName"]!.ToString();
        if (address.Scheme == "trojan")
        {
            proxy["password"] = settings["password"]!.ToString();
            proxy["sni"] = serverName;
        }
        else
        {
            proxy["uuid"] = settings["id"]!.ToString();
            proxy["tls"] = true;
            proxy["servername"] = serverName;
            if (address.Scheme == "vmess")
            {
                proxy["alterId"] = 0;
                proxy["cipher"] = settings["security"]!.ToString();
            }
            else
            {
                var flow = settings["flow"]!.ToString();
                if (flow.Length > 0)
                {
                    proxy["flow"] = flow;
                }
            }
        }
        if (xhttp)
        {
            var channel = stream["xhttpSettings"]!;
            var options = new JsonObject
            {
                ["path"] = channel["path"]!.ToString(),
                ["host"] = channel["host"]!.ToString(),
                ["mode"] = channel["mode"]!.ToString()
            };
            if (channel["extra"] is JsonObject extra && !AddOptions(options, extra))
            {
                return null;
            }
            proxy["xhttp-opts"] = options;
        }
        return proxy;
    }

    private static bool AddOptions(JsonObject target, JsonObject extra)
    {
        var session = extra["sessionIDPlacement"]?.ToString();
        var sequence = extra["seqPlacement"]?.ToString();
        if (session is (null or "" or "path") && sequence is not (null or "" or "path"))
        {
            return false;
        }
        foreach (var (key, node) in extra)
        {
            if (node is null)
            {
                return false;
            }
            var name = key switch
            {
                "sessionIDPlacement" => "session-placement",
                "sessionIDKey" => "session-key",
                "sessionIDTable" => "session-table",
                "sessionIDLength" => "session-length",
                "xmux" => "reuse-settings",
                "downloadSettings" => "download-settings",
                "headers" or "noGRPCHeader" or "xPaddingObfsMode" or "xPaddingBytes" or "xPaddingKey"
                    or "xPaddingHeader" or "xPaddingPlacement" or "xPaddingMethod" or "uplinkHTTPMethod"
                    or "seqPlacement" or "seqKey" or "uplinkDataPlacement" or "uplinkDataKey"
                    or "uplinkChunkSize" or "scMaxEachPostBytes" or "scMinPostsIntervalMs" =>
                        JsonNamingPolicy.KebabCaseLower.ConvertName(key),
                _ => null
            };
            if (name is null)
            {
                return false;
            }
            if (key is "xmux" or "downloadSettings")
            {
                var mode = target["mode"]!.ToString();
                var nested = key == "xmux" ? Reuse(node) : Download(node, mode);
                if (nested is null)
                {
                    return false;
                }
                target[name] = nested;
            }
            else
            {
                if (key is ("xPaddingBytes" or "sessionIDLength" or "uplinkChunkSize" or "scMaxEachPostBytes" or "scMinPostsIntervalMs")
                    && !ValidRange(node))
                {
                    return false;
                }
                target[name] = key is "headers" or "noGRPCHeader" or "xPaddingObfsMode" ? node.DeepClone() : node.ToString();
            }
        }
        return true;
    }

    private static bool ValidRange(JsonNode node)
    {
        var parts = node.ToString().Split('-');
        return parts.Length is 1 or 2 && int.TryParse(parts[0], out var first)
            && int.TryParse(parts[^1], out var last) && first >= 0 && last >= first;
    }

    private static JsonObject? Download(JsonNode stream, string mode)
    {
        var channel = stream["xhttpSettings"] as JsonObject ?? new JsonObject();
        var downloadMode = channel["mode"]?.ToString();
        var extra = channel["extra"] as JsonObject ?? channel;
        if (mode == "stream-one" || downloadMode is not (null or "" or "auto") && downloadMode != mode
            || extra.Any(pair => pair.Key is not ("host" or "path" or "mode" or "headers" or "xmux")))
        {
            return null;
        }
        var security = stream["security"]?.ToString();
        var auth = stream["realitySettings"] ?? stream["tlsSettings"];
        var key = auth?["password"] ?? auth?["publicKey"];
        var spider = auth?["spiderX"]?.ToString();
        if (spider is not (null or "" or "/"))
        {
            return null;
        }
        var path = channel["path"]?.ToString();
        var server = stream["address"]!.ToString().Trim('[', ']');
        var result = new JsonObject
        {
            ["server"] = server,
            ["port"] = stream["port"]!.DeepClone(),
            ["tls"] = security is "tls" or "reality",
            ["servername"] = auth?["serverName"]?.ToString() ?? server,
            ["client-fingerprint"] = auth?["fingerprint"]?.ToString() ?? (security == "reality" ? "chrome" : ""),
            ["alpn"] = auth?["alpn"]?.DeepClone() ?? new JsonArray(),
            ["reality-opts"] = new JsonObject
            {
                ["public-key"] = key?.ToString() ?? "",
                ["short-id"] = auth?["shortId"]?.ToString() ?? ""
            },
            ["path"] = string.IsNullOrEmpty(path) ? "/" : path,
            ["host"] = channel["host"]?.ToString() ?? "",
            ["headers"] = extra["headers"]?.DeepClone() ?? new JsonObject()
        };
        if (extra["xmux"] is { } xmux)
        {
            var reuse = Reuse(xmux);
            if (reuse is null)
            {
                return null;
            }
            result["reuse-settings"] = reuse;
        }
        return result;
    }

    private static JsonObject? Reuse(JsonNode source)
    {
        if (source is not JsonObject fields)
        {
            return null;
        }
        var target = new JsonObject();
        foreach (var (key, node) in fields)
        {
            if (node is null || key != "hKeepAlivePeriod" && !ValidRange(node))
            {
                return null;
            }
            var name = JsonNamingPolicy.KebabCaseLower.ConvertName(key);
            target[name] = key == "hKeepAlivePeriod" ? node.DeepClone() : node.ToString();
        }
        if (fields["maxConnections"]?.ToString() is not (null or "0")
            && fields["maxConcurrency"]?.ToString() is not (null or "0"))
        {
            return null;
        }
        return target;
    }
}
