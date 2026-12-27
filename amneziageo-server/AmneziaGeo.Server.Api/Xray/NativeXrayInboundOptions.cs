using System.Text.Json;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Xray;

internal static class NativeXrayInboundOptions
{
    internal static XrayInterfaceFields Validate(XrayInterfaceFields fields, XrayInterfaceSnapshot? current)
    {
        XrayInterfaceBuilder.ValidateProtocol(fields);
        if (fields.PublishedHost.Length == 0)
        {
            throw new XrayFailure("xray-host");
        }

        var saved = current?.Fields;
        var xhttp = fields.XhttpSettings ?? saved?.XhttpSettings;
        var reality = fields.RealitySettings ?? saved?.RealitySettings;
        var sniffing = fields.Sniffing ?? saved?.Sniffing;
        var sockopt = fields.Sockopt ?? saved?.Sockopt;
        if (xhttp is { } transport && !XrayHttpOptions.Valid(transport, fields.Mode, server: true))
        {
            throw new XrayFailure("xray-advanced");
        }
        ValidateObject(reality, Reality);
        ValidateObject(sniffing, Sniffing);
        ValidateObject(sockopt, Socket);

        var order = fields.SubSortIndex ?? saved?.SubSortIndex ?? 0;
        var variants = fields.PublishedVariants ?? saved?.PublishedVariants ?? [];
        if (order < 0 || variants.Length > 64)
        {
            throw new XrayFailure("xray-variants");
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var inboundId = current?.Inbound.Id;
        var normalized = new List<XrayHostGroup>();
        foreach (var group in variants)
        {
            if (group is null || group.Id is not { Length: > 0 and <= 64 }
                || !group.Id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
                || !ids.Add(group.Id) || group.Port is < 0 or > 65535 || group.SortOrder < 0
                || !Text(group.Remark) || group.Addresses is not { Length: > 0 and <= 64 }
                || group.InboundIds is { Length: > 0 } && (group.InboundIds.Length != 1 || group.InboundIds[0] != inboundId)
                || !Options(group.Options))
            {
                throw new XrayFailure("xray-variants");
            }
            foreach (var location in group.Addresses)
            {
                if (!Text(location))
                {
                    throw new XrayFailure("xray-variants");
                }
                var (address, port) = XrayPublication.Location(location, fields.PublishedHost, fields.Port);
                if (!XrayConfigLink.ValidPublication(address, port))
                {
                    throw new XrayFailure("xray-variants");
                }
            }
            var variant = group with { InboundIds = inboundId is { } id ? [id] : [] };
            normalized.Add(variant);
        }
        var validated = fields with
        {
            XhttpSettings = xhttp,
            RealitySettings = reality,
            Sniffing = sniffing,
            Sockopt = sockopt,
            PublishedVariants = [.. normalized],
            SubSortIndex = order,
            ExcludeFromSubscription = fields.ExcludeFromSubscription ?? saved?.ExcludeFromSubscription ?? false
        };
        XrayConfigLink.CheckPublication(validated);
        return validated;
    }

    private static bool Options(XrayHostOptions? options) =>
        options is null || options.Security is ("same" or "reality" or "")
            && Host(options.Sni) && Host(options.Host)
            && Text(options.Fingerprint) && Text(options.Alpn)
            && Text(options.Path) && (options.Path.Length == 0 || options.Path.StartsWith('/'))
            && !options.Path.Any(character => char.IsWhiteSpace(character) || character is '?' or '#')
            && !(options.AddressSni && options.EmptySni);

    private static bool Host(string value) =>
        value is { Length: 0 } || value is { Length: <= 253 } && Uri.CheckHostName(value) != UriHostNameType.Unknown;

    private static bool Text(string? value) => value is { Length: <= 512 } && !value.Any(char.IsControl);

    private static void ValidateObject(JsonElement? element, Func<string, JsonElement, bool> allowed)
    {
        if (element is { } value && !XrayHttpOptions.Object(value, allowed))
        {
            throw new XrayFailure("xray-advanced");
        }
    }

    private static bool Reality(string name, JsonElement value) => name switch
    {
        "show" => Boolean(value),
        "xver" => Integer(value) && value.GetInt32() <= 2,
        "maxTimeDiff" => Unsigned(value),
        "minClientVer" or "maxClientVer" => String(value),
        "limitFallbackUpload" or "limitFallbackDownload" => Fallback(value),
        _ => false
    };

    private static bool Fallback(JsonElement value)
    {
        ValidateObject(value, (name, number) => name is ("afterBytes" or "bytesPerSec" or "burstBytesPerSec") && Unsigned(number));
        return true;
    }

    private static bool Sniffing(string name, JsonElement value) => name switch
    {
        "enabled" or "metadataOnly" or "routeOnly" => Boolean(value),
        "domainsExcluded" or "ipsExcluded" => Strings(value),
        "destOverride" => Strings(value) && value.EnumerateArray().All(item =>
            item.GetString() is "http" or "tls" or "https" or "ssl" or "quic" or "fakedns" or "fakedns+others"),
        _ => false
    };

    private static bool Socket(string name, JsonElement value) => name switch
    {
        "tcpFastOpen" => Boolean(value) || Integer(value),
        "tcpKeepAliveInterval" or "tcpKeepAliveIdle" or "tcpWindowClamp" or "tcpMaxSeg" or "tcpUserTimeout" =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        "acceptProxyProtocol" or "tcpMptcp" or "v6only" => Boolean(value),
        "tcpCongestion" or "interface" => String(value),
        "trustedXForwardedFor" => Strings(value),
        _ => false
    };

    private static bool Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool Integer(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0;

    private static bool Unsigned(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out _);

    private static bool String(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return Text(text);
    }

    private static bool Strings(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(String);
}
