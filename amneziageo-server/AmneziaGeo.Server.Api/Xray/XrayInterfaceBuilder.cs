using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Core.Crypto;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayInterfaceBuilder
{
    internal static bool SupportsProtocol(string protocol) => protocol is "vless" or "vmess" or "trojan";

    internal static void ValidateProtocol(XrayInterfaceFields fields)
    {
        if (!SupportsProtocol(fields.Protocol) || fields.Transport is not ("tcp" or "xhttp")
            || fields.Security != "reality"
            || fields.Flow != "" && (fields.Flow != "xtls-rprx-vision" || fields.Protocol != "vless" || fields.Transport != "tcp"))
        {
            throw new XrayFailure("xray-protocol");
        }
    }

    internal static XrayInterfaceFields Validate(
        XrayInterfaceFields request,
        bool create,
        bool hasKey,
        XrayInterfaceFields? previous = null)
    {
        if (!create && previous is not null)
        {
            request = request.InheritProtocol(previous);
        }
        ValidateProtocol(request);
        if (request.Transport == "tcp")
        {
            request = request with
            {
                Host = request.Host ?? previous?.Host ?? string.Empty,
                Path = string.IsNullOrEmpty(request.Path) ? previous?.Path ?? "/" : request.Path,
                Mode = string.IsNullOrEmpty(request.Mode) ? previous?.Mode ?? "auto" : request.Mode
            };
        }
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
        return request with
        {
            Name = name,
            Listen = listen,
            Host = host,
            Path = path,
            Target = target,
            ServerNames = names,
            ShortIds = ids,
            PrivateKey = string.IsNullOrEmpty(key) ? null : key,
            PublishedHost = publishedHost
        };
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

    internal static XrayInboundCreate Create(
        Guid id,
        XrayInterfaceFields fields,
        IEnumerable<(Guid Credential, string Email)>? members = null)
    {
        ValidateProtocol(fields);
        var clients = new JsonArray();
        foreach (var member in members ?? [])
        {
            var user = new JsonObject { ["email"] = member.Email };
            var key = fields.Protocol == "trojan" ? "password" : "id";
            user[key] = member.Credential.ToString("D");
            if (fields.Flow.Length > 0)
            {
                user["flow"] = fields.Flow;
            }
            clients.Add(user);
        }
        var defaults = new JsonObject { ["clients"] = clients };
        if (fields.Protocol == "vless")
        {
            defaults["decryption"] = "none";
        }
        var disabled = new { enabled = false };
        var settings = JsonSerializer.SerializeToElement(defaults);
        var sniffing = fields.Sniffing ?? JsonSerializer.SerializeToElement(disabled);
        var stream = Stream(fields);
        var json = JsonSerializer.SerializeToElement(stream);
        return new XrayInboundCreate(id, fields.Name, fields.Protocol, fields.Listen, fields.Port, false, settings, json, sniffing);
    }

    private static JsonObject Stream(XrayInterfaceFields fields)
    {
        var stream = new JsonObject
        {
            ["network"] = fields.Transport == "tcp" ? "raw" : fields.Transport,
            ["security"] = fields.Security
        };
        if (fields.Sockopt is { } sockopt)
        {
            stream["sockopt"] = Object(sockopt);
        }
        if (fields.Transport == "xhttp")
        {
            var options = fields.XhttpSettings ?? default;
            var xhttp = Object(options);
            xhttp["host"] = fields.Host;
            xhttp["path"] = fields.Path;
            xhttp["mode"] = fields.Mode;
            stream["xhttpSettings"] = xhttp;
        }

        var security = fields.RealitySettings ?? default;
        var reality = Object(security);
        reality["target"] = fields.Target;
        reality["serverNames"] = JsonSerializer.SerializeToNode(fields.ServerNames);
        reality["shortIds"] = JsonSerializer.SerializeToNode(fields.ShortIds);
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

        stream["realitySettings"] = reality;
        return stream;
    }

    internal static string[] Changes(XrayInterfaceFields current, XrayInterfaceFields desired)
    {
        var rename = current.Name != desired.Name;
        var listen = current.Listen != desired.Listen || current.Port != desired.Port;
        var transport = current.Protocol != desired.Protocol || current.Transport != desired.Transport
            || current.Security != desired.Security || current.Flow != desired.Flow
            || current.Host != desired.Host || current.Path != desired.Path || current.Mode != desired.Mode
            || !Same(current.XhttpSettings, desired.XhttpSettings) || !Same(current.Sniffing, desired.Sniffing)
            || !Same(current.Sockopt, desired.Sockopt);
        var reality = current.Target != desired.Target || desired.PrivateKey is not null || !current.ServerNames.SequenceEqual(desired.ServerNames)
            || !current.ShortIds.SequenceEqual(desired.ShortIds) || !Same(current.RealitySettings, desired.RealitySettings);
        var publication = current.PublishedHost != desired.PublishedHost || current.PublishedPort != desired.PublishedPort
            || current.SubSortIndex != desired.SubSortIndex || current.ExcludeFromSubscription != desired.ExcludeFromSubscription
            || !SameVariants(current.PublishedVariants, desired.PublishedVariants);
        var changes = new List<string>();
        Add(rename, "name");
        Add(listen, "listen");
        Add(transport, "transport");
        Add(reality, "reality");
        Add(publication, "publication");
        return [.. changes];

        void Add(bool changed, string name)
        {
            if (changed)
            {
                changes.Add(name);
            }
        }
    }

    private static bool Same(JsonElement? first, JsonElement? second) =>
        first is { } left && second is { } right ? JsonElement.DeepEquals(left, right) : first is null && second is null;

    private static bool SameVariants(XrayHostGroup[]? first, XrayHostGroup[]? second)
    {
        if (ReferenceEquals(first, second))
        {
            return true;
        }
        var left = JsonSerializer.SerializeToElement(first);
        var right = JsonSerializer.SerializeToElement(second);
        return JsonElement.DeepEquals(left, right);
    }

    internal static bool Matches(XrayInterfaceSnapshot row, XrayInterfaceFields fields)
    {
        var actual = row.Fields;
        var reality = XrayJson.Field(row.Stream, "realitySettings");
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
        var link = XrayJson.Field(reality, "settings");
        return privateKey == XrayJson.String(reality, "privateKey") && encoded == XrayJson.String(link, "publicKey");
    }

    internal static bool ChecksDependencies(string action, bool? enabled, bool addressChanged) =>
        action == "delete" || action == "switch" && enabled == false || action == "edit" && addressChanged;

    internal static string? DependencyBlock(string action, XrayInterfaceSnapshot inbound, XrayDependencies dependencies)
    {
        if (dependencies.FallBacks)
        {
            return "xray-fallbacks";
        }
        if (action == "delete" && (inbound.Inbound.Enabled || inbound.ClientCount > 0 || dependencies.Hosts || dependencies.Rules))
        {
            return "xray-in-use";
        }
        return null;
    }

    internal static bool PreservesTag(XrayInterfaceSnapshot current, XrayInterfaceFields fields) =>
        current.Inbound.Port == fields.Port
        || !current.Inbound.Tag.StartsWith("inbound-", StringComparison.Ordinal);

    internal static void CheckPort(XrayInterfaceInventory inventory, string listen, int port, int? id)
    {
        if (inventory.Inbounds.Any(row => PortOverlap(row.Inbound, row.Stream, listen, port, id)))
        {
            throw new XrayFailure("xray-port-conflict");
        }
    }

    internal static bool PortOverlap(
        XrayInbound row,
        JsonElement stream,
        string listen,
        int port,
        int? id)
    {
        var network = XrayJson.String(stream, "network");
        return row.Local && row.Enabled && row.Id != id && row.Port == port
            && row.Protocol is not ("wireguard" or "amneziawg" or "hysteria" or "tuic" or "tun")
            && network is not ("kcp" or "mkcp" or "hysteria")
            && Overlaps(row.Listen, listen);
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
