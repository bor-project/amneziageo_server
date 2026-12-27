using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayConfigLink
{
    private sealed record Profile(XrayInterfaceFields Fields, string Key, string Fingerprint, string Spider, string? Extra);

    internal static void CheckPublication(XrayInterfaceFields fields)
    {
        var transport = fields.XhttpSettings ?? default;
        var extra = Options(transport);
        var key = new string('A', 43);
        var profile = new Profile(fields, key, "chrome", "", extra);
        var credential = Guid.NewGuid();
        var longestName = new string('\u0800', ClientRules.MaxNameLength);
        var port = fields.PublishedPort ?? fields.Port;
        Check(fields.PublishedHost, port, longestName, null);
        foreach (var group in fields.PublishedVariants ?? [])
        {
            var title = group.Remark.Length > 0 ? longestName + " · " + group.Remark : longestName;
            var defaultPort = group.Port > 0 ? group.Port : port;
            foreach (var location in group.Addresses)
            {
                var (address, targetPort) = XrayPublication.Location(location, fields.PublishedHost, defaultPort);
                Check(address, targetPort, title, group.Options);
            }
        }

        void Check(string address, int targetPort, string title, XrayHostOptions? options)
        {
            var link = Compose(profile, credential, address, targetPort, title, options);
            if (XrayProfileLink.Address(link) is null)
            {
                throw new XrayFailure("xray-advanced");
            }
        }
    }

    internal static string? Build(
        XrayInterfaceSnapshot inbound,
        Guid credential,
        string address,
        int port,
        string title,
        XrayHostOptions? options = null)
    {
        if (!inbound.Editable || credential == Guid.Empty || !ValidPublication(address, port))
        {
            return null;
        }
        var decryption = XrayJson.String(inbound.Settings, "decryption");
        if (decryption is not ("" or "none"))
        {
            return null;
        }

        var reality = XrayJson.Field(inbound.Stream, "realitySettings");
        var key = XrayJson.String(reality, "privateKey");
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
        var settings = XrayJson.Field(reality, "settings");
        var fingerprint = XrayJson.String(settings, "fingerprint");
        var spider = XrayJson.String(settings, "spiderX");
        var transport = XrayJson.Field(inbound.Stream, "xhttpSettings");
        var extra = Options(transport);
        var profile = new Profile(inbound.Fields, encoded, fingerprint, spider, extra);
        return Compose(profile, credential, address, port, title, options);
    }

    private static string? Compose(
        Profile profile,
        Guid credential,
        string address,
        int port,
        string title,
        XrayHostOptions? options)
    {
        var fields = profile.Fields;
        var serverName = fields.ServerNames.FirstOrDefault(name => name.Length > 0) ?? "127.0.0.1";
        var shortId = fields.ShortIds.FirstOrDefault() ?? string.Empty;
        var security = options?.Security switch
        {
            null or "" or "same" or "reality" => "reality",
            "tls" => "tls",
            "none" => "none",
            _ => null
        };
        if (security is null)
        {
            return null;
        }

        var path = options is { Path.Length: > 0 } ? options.Path : fields.Path;
        var httpHost = options is { Host.Length: > 0 } ? options.Host : fields.Host;
        var sni = options switch
        {
            { EmptySni: true } => "",
            { AddressSni: true } => address.Trim('[', ']'),
            { Sni.Length: > 0 } => options.Sni,
            _ => serverName
        };
        var defaultFingerprint = profile.Fingerprint.Length > 0 ? profile.Fingerprint : "chrome";
        var selectedFingerprint = options is { Fingerprint.Length: > 0 } ? options.Fingerprint : defaultFingerprint;
        var items = new Dictionary<string, string?>
        {
            ["type"] = fields.Transport, ["security"] = security
        };
        if (fields.Protocol == "vless")
        {
            items["encryption"] = "none";
            if (fields.Flow.Length > 0)
            {
                items["flow"] = fields.Flow;
            }
        }
        if (fields.Transport == "xhttp")
        {
            items["path"] = path;
            items["mode"] = fields.Mode;
        }
        if (security is "reality" or "tls")
        {
            items["sni"] = sni;
            items["fp"] = selectedFingerprint;
            if (options is { Alpn.Length: > 0 })
            {
                items["alpn"] = options.Alpn;
            }
        }
        if (security == "reality")
        {
            items["pbk"] = profile.Key;
            items["sid"] = shortId;
            items["spx"] = profile.Spider;
        }
        if (fields.Transport == "xhttp" && httpHost.Length > 0)
        {
            items["host"] = httpHost;
        }
        if (fields.Transport == "xhttp" && profile.Extra is not null)
        {
            items["extra"] = profile.Extra;
        }

        var portText = port.ToString(CultureInfo.InvariantCulture);
        var server = address.Trim('[', ']');
        if (fields.Protocol == "vmess")
        {
            var values = new Dictionary<string, string>
            {
                ["v"] = "2", ["ps"] = title, ["add"] = server, ["port"] = portText,
                ["id"] = credential.ToString("D"), ["aid"] = "0", ["scy"] = "auto",
                ["net"] = fields.Transport, ["type"] = "none", ["tls"] = security
            };
            foreach (var (key, value) in items)
            {
                if (key is not ("type" or "security") && value is not null)
                {
                    values[key] = value;
                }
            }
            var json = JsonSerializer.SerializeToUtf8Bytes(values);
            return "vmess://" + Convert.ToBase64String(json);
        }
        var host = server.Contains(':') ? "[" + server + "]" : server;
        var endpoint = $"{fields.Protocol}://{credential:D}@{host}:{portText}";
        var uri = QueryHelpers.AddQueryString(endpoint, items);
        return uri + "#" + Uri.EscapeDataString(title);
    }

    internal static bool ValidPublication(string host, int port) =>
        port is > 0 and <= 65535 && Uri.CheckHostName(host.Trim('[', ']')) != UriHostNameType.Unknown;

    private static string? Options(JsonElement config)
    {
        var extra = XrayJson.Field(config, "extra");
        var options = new JsonObject();
        var source = extra.ValueKind == JsonValueKind.Object ? extra : config;
        if (source.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var field in source.EnumerateObject())
        {
            if (XrayHttpOptions.Public(field.Name, field.Value))
            {
                var text = field.Value.GetRawText();
                options[field.Name] = JsonNode.Parse(text);
            }
        }
        return options.Count > 0 ? options.ToJsonString() : null;
    }
}
