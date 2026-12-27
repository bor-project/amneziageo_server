using System.Buffers.Text;
using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayHttpOptions
{
    internal static bool Valid(JsonElement options, string mode, bool server = false)
    {
        if (!Object(options, (name, value) => server && name is ("serverMaxHeaderBytes" or "scMaxBufferedPosts")
                ? Integer(value)
                : Public(name, value)))
        {
            return false;
        }
        if (mode == "stream-one" && options.TryGetProperty("downloadSettings", out _))
        {
            return false;
        }

        var method = options.TryGetProperty("uplinkHTTPMethod", out var request) ? request.GetString() : null;
        var placement = options.TryGetProperty("uplinkDataPlacement", out var upload) ? upload.GetString() : null;
        var packetOnly = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) || placement is "cookie" or "header";
        return mode == "packet-up" || !packetOnly;
    }

    internal static bool Public(string name, JsonElement value) => name switch
    {
        "noGRPCHeader" or "noSSEHeader" or "xPaddingObfsMode" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "xPaddingBytes" or "sessionIDLength" or "uplinkChunkSize" or "scMaxEachPostBytes"
            or "scMinPostsIntervalMs" or "scStreamUpServerSecs" => Range(value),
        "xPaddingPlacement" => Text(value) && value.GetString() is "" or "cookie" or "header" or "query" or "queryInHeader",
        "xPaddingMethod" => Text(value) && value.GetString() is "" or "repeat-x" or "tokenish",
        "seqPlacement" or "sessionIDPlacement" => Text(value) && value.GetString() is "" or "path" or "cookie" or "header" or "query",
        "uplinkDataPlacement" => Text(value) && value.GetString() is "" or "auto" or "body" or "cookie" or "header",
        "uplinkHTTPMethod" or "xPaddingKey" or "xPaddingHeader" or "sessionIDKey" or "sessionIDTable"
            or "seqKey" or "uplinkDataKey" => Text(value),
        "headers" => Object(value, Header),
        "xmux" => Object(value, Multiplex),
        "downloadSettings" => Download(value),
        _ => false
    };

    private static bool Header(string name, JsonElement value) =>
        name.Length is > 0 and <= 128 && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
        && !name.Equals("host", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("authorization", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("cookie", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("token", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("secret", StringComparison.OrdinalIgnoreCase)
        && !name.Contains("password", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith("key", StringComparison.OrdinalIgnoreCase)
        && Text(value);

    private static bool Multiplex(string name, JsonElement value) => name switch
    {
        "maxConcurrency" or "maxConnections" or "cMaxReuseTimes" or "hMaxRequestTimes" or "hMaxReusableSecs" => Range(value),
        "hKeepAlivePeriod" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        _ => false
    };

    private static bool Download(JsonElement stream)
    {
        if (!Object(stream, DownloadField)
            || !stream.TryGetProperty("address", out _) || !stream.TryGetProperty("port", out _)
            || !stream.TryGetProperty("network", out _))
        {
            return false;
        }

        var tls = stream.TryGetProperty("tlsSettings", out _);
        var reality = stream.TryGetProperty("realitySettings", out _);
        var security = stream.TryGetProperty("security", out var property) ? property.GetString() : "none";
        return security switch
        {
            "tls" => !reality,
            "reality" => !tls && reality,
            "" or "none" => !tls && !reality,
            _ => false
        };
    }

    private static bool DownloadField(string name, JsonElement value) => name switch
    {
        "address" => Host(value),
        "port" => Integer(value) && value.GetInt32() is > 0 and <= 65535,
        "network" => Text(value) && value.GetString() is "xhttp" or "splithttp",
        "security" => Text(value),
        "tlsSettings" => Object(value, Tls),
        "realitySettings" => Object(value, Reality)
            && value.TryGetProperty("password", out _) != value.TryGetProperty("publicKey", out _),
        "xhttpSettings" => Object(value, Channel) && (!value.TryGetProperty("extra", out _)
            || value.EnumerateObject().All(entry => entry.Name is "host" or "path" or "mode" or "extra")),
        _ => false
    };

    private static bool Channel(string name, JsonElement value) => name switch
    {
        "host" => Text(value),
        "path" => Text(value) && (value.ValueEquals("") || value.GetString()!.StartsWith('/')),
        "mode" => Text(value) && value.GetString() is "" or "auto" or "stream-up" or "stream-one" or "packet-up",
        "extra" => Object(value, ChannelOption),
        _ => ChannelOption(name, value)
    };

    private static bool ChannelOption(string name, JsonElement value) => name != "downloadSettings" && Public(name, value);

    private static bool Tls(string name, JsonElement value) => name switch
    {
        "serverName" or "fingerprint" => Text(value),
        "alpn" => value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(Text),
        _ => false
    };

    private static bool Reality(string name, JsonElement value) => name switch
    {
        "serverName" or "fingerprint" or "spiderX" => Text(value),
        "password" or "publicKey" => Text(value) && value.GetString() is { Length: 43 } key && Base64Url.IsValid(key),
        "shortId" => Text(value) && value.GetString() is { Length: <= 16 } id && id.Length % 2 == 0 && id.All(char.IsAsciiHexDigit),
        _ => false
    };

    internal static bool Object(JsonElement value, Func<string, JsonElement, bool> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return value.EnumerateObject().All(entry => names.Add(entry.Name) && allowed(entry.Name, entry.Value));
    }

    private static bool Host(JsonElement value)
    {
        var address = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return address is { Length: > 0 and <= 253 } && Uri.CheckHostName(address) != UriHostNameType.Unknown;
    }

    private static bool Text(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= 512 } text && !text.Any(char.IsControl);

    private static bool Integer(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0;

    private static bool Range(JsonElement value)
    {
        if (Integer(value))
        {
            return true;
        }
        if (!Text(value))
        {
            return false;
        }
        var parts = value.GetString()!.Split('-');
        return parts.Length is 1 or 2 && parts.All(part => int.TryParse(part, out var number) && number >= 0);
    }
}
