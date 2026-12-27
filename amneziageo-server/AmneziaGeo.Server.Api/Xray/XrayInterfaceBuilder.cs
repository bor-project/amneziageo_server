using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Core.Crypto;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayInterfaceBuilder
{
    internal static XrayInterfaceFields Validate(XrayInterfaceFields request, bool create, bool hasKey)
    {
        var name = Required(request.Name, 128);
        var listen = request.Listen?.Trim() ?? string.Empty;
        if (listen.Length != 0 && !IPAddress.TryParse(listen, out _))
        {
            throw new XrayFailure("xray-listen");
        }

        if (request.Port is < 1 or > 65535 || request.PublishedPort is < 1 or > 65535)
        {
            throw new XrayFailure("xray-port");
        }

        var path = Required(request.Path, 512);
        if (!path.StartsWith('/') || path.Any(character => char.IsWhiteSpace(character) || character is '?' or '#'))
        {
            throw new XrayFailure("xray-path");
        }

        if (request.Mode is not ("auto" or "packet-up" or "stream-up" or "stream-one"))
        {
            throw new XrayFailure("xray-mode");
        }

        var target = Required(request.Target, 512);
        if (!Target(target))
        {
            throw new XrayFailure("xray-target");
        }

        var names = request.ServerNames?.Select(value => value?.Trim() ?? string.Empty).ToArray() ?? [];
        if (names.Length is < 1 or > 32 || names.Any(value => value.Length > 253 || value.Length != 0 && Uri.CheckHostName(value) != UriHostNameType.Dns))
        {
            throw new XrayFailure("xray-server-names");
        }

        var ids = request.ShortIds?.Select(value => value?.Trim().ToLowerInvariant() ?? string.Empty).ToArray() ?? [];
        if (ids.Length is < 1 or > 32 || ids.Any(value => value.Length > 16 || value.Length % 2 != 0 || !value.All(Uri.IsHexDigit)))
        {
            throw new XrayFailure("xray-short-ids");
        }

        var key = request.PrivateKey?.Trim();
        if (!string.IsNullOrEmpty(key))
        {
            if (key.Length != 43 || !key.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            {
                throw new XrayFailure("xray-private-key");
            }
        }
        else if (!create && !hasKey)
        {
            throw new XrayFailure("xray-private-key");
        }

        var host = Host(request.Host);
        var publishedHost = Host(request.PublishedHost);
        return new XrayInterfaceFields(name, listen, request.Port, host, path, request.Mode, target,
            names, ids, string.IsNullOrEmpty(key) ? null : key, publishedHost, request.PublishedPort);
    }

    internal static XrayInterfaceFields WithGeneratedKey(XrayInterfaceFields fields)
    {
        if (fields.PrivateKey is not null)
        {
            return fields;
        }

        var pair = Curve25519.Create();
        var encoded = Convert.FromBase64String(pair.PrivateKey);
        var key = WebEncoders.Base64UrlEncode(encoded);
        return fields with { PrivateKey = key };
    }

    internal static XrayInboundCreate Create(Guid id, XrayInterfaceFields fields)
    {
        var settings = JsonSerializer.SerializeToElement(new { decryption = "none", encryption = "none", clients = Array.Empty<object>() });
        var sniffing = JsonSerializer.SerializeToElement(new { enabled = false });
        var stream = Stream(default, fields);
        var json = JsonSerializer.SerializeToElement(stream);
        return new XrayInboundCreate(id, fields.Name, "vless", fields.Listen, fields.Port, false, settings, json, sniffing);
    }

    internal static JsonObject Patch(XrayInterfaceSnapshot current, XrayInterfaceFields fields)
    {
        var patch = Object(current.Data);
        patch.Remove("clientStats");
        patch["remark"] = fields.Name;
        patch["listen"] = fields.Listen;
        patch["port"] = fields.Port;
        patch["settings"] = current.Settings.GetRawText();
        patch["sniffing"] = current.Sniffing.GetRawText();
        var stream = Stream(current.Stream, fields, current.Fields);
        patch["streamSettings"] = stream.ToJsonString();
        return patch;
    }

    private static JsonObject Stream(JsonElement original, XrayInterfaceFields fields, XrayInterfaceFields? previous = null)
    {
        var stream = Object(original);
        if (previous is null)
        {
            stream["network"] = "xhttp";
            stream["security"] = "reality";
        }

        var xhttp = stream["xhttpSettings"]?.AsObject() ?? new JsonObject();
        var reality = stream["realitySettings"]?.AsObject() ?? new JsonObject();
        if (previous?.Host != fields.Host)
        {
            xhttp["host"] = fields.Host;
        }
        if (previous?.Path != fields.Path)
        {
            xhttp["path"] = fields.Path;
        }
        if (previous?.Mode != fields.Mode)
        {
            xhttp["mode"] = fields.Mode;
        }
        if (previous?.Target != fields.Target)
        {
            var targetField = reality.ContainsKey("dest") && !reality.ContainsKey("target") ? "dest" : "target";
            reality[targetField] = fields.Target;
        }
        if (previous is null || !fields.ServerNames.SequenceEqual(previous.ServerNames))
        {
            reality["serverNames"] = JsonSerializer.SerializeToNode(fields.ServerNames);
        }
        if (previous is null || !fields.ShortIds.SequenceEqual(previous.ShortIds))
        {
            reality["shortIds"] = JsonSerializer.SerializeToNode(fields.ShortIds);
        }
        if (fields.PrivateKey is not null)
        {
            var key = WebEncoders.Base64UrlDecode(fields.PrivateKey);
            var publicKey = Curve25519.PublicOf(key);
            var link = reality["settings"] as JsonObject ?? new JsonObject();
            link["publicKey"] = WebEncoders.Base64UrlEncode(publicKey);
            link["fingerprint"] ??= "chrome";
            reality["settings"] = link;
            reality["privateKey"] = fields.PrivateKey;
        }

        stream["xhttpSettings"] = xhttp;
        stream["realitySettings"] = reality;
        return stream;
    }

    internal static string[] Changes(XrayInterfaceFields current, XrayInterfaceFields desired)
    {
        var changes = new List<string>();
        Add(current.Name != desired.Name, "name");
        Add(current.Listen != desired.Listen || current.Port != desired.Port, "listen");
        Add(current.Host != desired.Host || current.Path != desired.Path || current.Mode != desired.Mode, "transport");
        Add(current.Target != desired.Target || desired.PrivateKey is not null || !current.ServerNames.SequenceEqual(desired.ServerNames)
            || !current.ShortIds.SequenceEqual(desired.ShortIds), "reality");
        Add(current.PublishedHost != desired.PublishedHost || current.PublishedPort != desired.PublishedPort, "publication");
        return [.. changes];

        void Add(bool changed, string name)
        {
            if (changed)
            {
                changes.Add(name);
            }
        }
    }

    internal static bool Matches(XrayInterfaceSnapshot row, XrayInterfaceFields fields)
    {
        var actual = row.Fields;
        var reality = XuiJson.Field(row.Stream, "realitySettings");
        var keyMatches = MatchesKey(reality, fields.PrivateKey);
        var expected = fields with { PrivateKey = null, PublishedHost = actual.PublishedHost, PublishedPort = actual.PublishedPort };
        return keyMatches && Changes(actual, expected).Length == 0;
    }

    private static bool MatchesKey(JsonElement reality, string? privateKey)
    {
        if (privateKey is null)
        {
            return true;
        }

        var key = WebEncoders.Base64UrlDecode(privateKey);
        var publicKey = Curve25519.PublicOf(key);
        var encoded = WebEncoders.Base64UrlEncode(publicKey);
        var link = XuiJson.Field(reality, "settings");
        return privateKey == XuiJson.String(reality, "privateKey") && encoded == XuiJson.String(link, "publicKey");
    }

    internal static bool Overlaps(string first, string second)
    {
        var a = ParsedAddress(first);
        var b = ParsedAddress(second);
        if (a is null || b is null || a.Equals(IPAddress.IPv6Any) || b.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        return a.AddressFamily == b.AddressFamily && (a.Equals(b) || a.Equals(IPAddress.Any) || b.Equals(IPAddress.Any));
    }

    private static IPAddress? ParsedAddress(string value)
    {
        if (!IPAddress.TryParse(value, out var address))
        {
            return null;
        }
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    internal static string[] Strings(JsonElement element) => element.ValueKind == JsonValueKind.Array
        ? [.. element.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)]
        : [];

    private static JsonObject Object(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return new JsonObject();
        }
        var text = element.GetRawText();
        return (JsonObject)JsonNode.Parse(text)!;
    }

    private static bool Target(string target)
    {
        if (target.Any(char.IsWhiteSpace) || !Uri.TryCreate("https://" + target, UriKind.Absolute, out var value)
            || value.UserInfo.Length != 0 || value.AbsolutePath != "/" || value.Query.Length != 0 || value.Fragment.Length != 0)
        {
            return false;
        }
        var separator = target.LastIndexOf(':');
        return separator > 0 && int.TryParse(target.AsSpan(separator + 1), out var port) && port is > 0 and <= 65535
            && (value.HostNameType != UriHostNameType.Unknown);
    }

    private static string Host(string? text)
    {
        var value = text?.Trim() ?? string.Empty;
        if (value.Length > 253 || (value.Length > 0 && Uri.CheckHostName(value) == UriHostNameType.Unknown))
        {
            throw new XrayFailure("xray-host");
        }
        return value;
    }

    private static string Required(string? text, int limit)
    {
        var value = text?.Trim() ?? string.Empty;
        if (value.Length == 0 || value.Length > limit || value.Any(char.IsControl))
        {
            throw new XrayFailure("xray-fields");
        }
        return value;
    }
}
