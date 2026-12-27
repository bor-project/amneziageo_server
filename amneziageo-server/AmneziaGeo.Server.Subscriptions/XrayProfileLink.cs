using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Subscriptions;

public static class XrayProfileLink
{
    private const string Vmess = "vmess://";
    private const string Hello = "ag-hello";
    private const int MaxLength = 8192;
    private const int MaxSignedLength = 16384;

    public static Uri? Address(string? link)
    {
        if (link is not { Length: > 8 and <= MaxSignedLength } || link.Any(char.IsWhiteSpace) || link.Any(char.IsControl))
        {
            return null;
        }
        if (link.StartsWith(Vmess, StringComparison.Ordinal))
        {
            return Read(link)?.Address;
        }
        if (link.Length > MaxLength || !link.StartsWith("vless://", StringComparison.Ordinal)
            && !link.StartsWith("trojan://", StringComparison.Ordinal))
        {
            return null;
        }

        return Uri.TryCreate(link, UriKind.Absolute, out var address)
            && address.HostNameType != UriHostNameType.Unknown && address.Port is > 0 and <= 65535
            && Credential(address) is not null
                ? address : null;
    }

    internal static string? Credential(Uri address)
    {
        if (address.Scheme != "trojan")
        {
            return Guid.TryParseExact(address.UserInfo, "D", out var id) && id != Guid.Empty
                ? id.ToString("D") : null;
        }

        const string prefix = "trojan://";
        var source = address.OriginalString;
        if (address.UserInfo.Length == 0 || source.Length > MaxLength
            || !source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var authority = source.AsSpan(prefix.Length);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0)
        {
            authority = authority[..end];
        }
        var separator = authority.IndexOf('@');
        if (separator <= 0 || separator != authority.LastIndexOf('@') || authority.Contains('\\'))
        {
            return null;
        }

        var encoded = authority[..separator];
        var capacity = Encoding.UTF8.GetMaxByteCount(encoded.Length);
        var bytes = new byte[capacity];
        var count = 0;
        while (!encoded.IsEmpty)
        {
            if (encoded[0] == '%')
            {
                if (encoded.Length < 3)
                {
                    return null;
                }
                var digits = encoded.Slice(1, 2);
                if (!byte.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                {
                    return null;
                }
                bytes[count++] = value;
                encoded = encoded[3..];
                continue;
            }

            var status = Rune.DecodeFromUtf16(encoded, out var rune, out var consumed);
            if (status != OperationStatus.Done || Rune.IsWhiteSpace(rune))
            {
                return null;
            }
            var destination = bytes.AsSpan(count);
            count += rune.EncodeToUtf8(destination);
            encoded = encoded[consumed..];
        }
        var data = bytes.AsSpan(0, count);
        if (!Utf8.IsValid(data))
        {
            return null;
        }
        var password = Encoding.UTF8.GetString(data);
        return string.IsNullOrWhiteSpace(password) || password.Any(char.IsControl)
            || password.Contains('\u2028') || password.Contains('\u2029') ? null : password;
    }

    public static string? WithHello(string link, string? token)
    {
        if (link is not { Length: > 8 and <= MaxSignedLength } || !link.StartsWith(Vmess, StringComparison.Ordinal)
            || link.Any(char.IsWhiteSpace) || Read(link) is not { } parsed)
        {
            return null;
        }

        var fields = parsed.Fields;
        if (token is null)
        {
            if (!fields.Remove(Hello))
            {
                return link;
            }
        }
        else
        {
            if (!ValidTicket(token) || fields.ContainsKey(Hello))
            {
                return null;
            }
            fields[Hello] = JsonSerializer.SerializeToElement(token);
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields);
        var result = Vmess + Convert.ToBase64String(bytes);
        var limit = token is null ? MaxLength : MaxSignedLength;
        return result.Length <= limit ? result : null;
    }

    private static bool ValidTicket(string value) =>
        value.Length is > 0 and <= 4096 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static (Uri Address, Dictionary<string, JsonElement> Fields)? Read(string link)
    {
        var payload = link.AsSpan(Vmess.Length);
        var buffer = new byte[payload.Length];
        if (!Convert.TryFromBase64Chars(payload, buffer, out var count))
        {
            if (!Base64Url.IsValid(payload))
            {
                return null;
            }
            buffer = Base64Url.DecodeFromChars(payload);
            count = buffer.Length;
        }

        try
        {
            var bytes = buffer.AsMemory(0, count);
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in root.EnumerateObject())
            {
                if (!names.Add(property.Name) || property.Name.Length == 0 || property.Name.Any(char.IsControl)
                    || property.Name != Hello && property.Name.Equals(Hello, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                var value = property.Value;
                if (value.ValueKind != JsonValueKind.String
                    && !(value.ValueKind == JsonValueKind.Number && property.Name is "v" or "aid" or "port")
                    && !(value.ValueKind == JsonValueKind.Object && property.Name == "extra"))
                {
                    return null;
                }
                fields[property.Name] = value.Clone();
            }

            var address = Normalize(fields);
            if (address is null || link.Length > MaxLength && !fields.ContainsKey(Hello))
            {
                return null;
            }
            return (address, fields);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning("{0}", ex);
            return null;
        }
    }

    private static Uri? Normalize(Dictionary<string, JsonElement> fields)
    {
        var identifier = Text("id");
        var digits = Text("port");
        var host = Text("add");
        var network = Text("net");
        var security = Text("tls");
        var title = Text("ps");
        var ticket = Text(Hello);
        if (Text("v") != "2" || !Guid.TryParseExact(identifier, "D", out var id) || id == Guid.Empty
            || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535
            || Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Contains('%')
            || title.Any(char.IsControl) || network.Any(char.IsControl) || security.Any(char.IsControl)
            || fields.ContainsKey(Hello) && !ValidTicket(ticket))
        {
            return null;
        }

        var parameters = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = network.Length == 0 ? "tcp" : network,
            ["security"] = security.Length == 0 ? "none" : security
        };
        foreach (var (key, value) in fields)
        {
            if (key is "v" or "id" or "port" or "add" or "ps" or "net" or "tls")
            {
                continue;
            }
            var field = key == "type" ? "headerType" : key;
            var text = value.ToString();
            if (text.Any(char.IsControl) || !parameters.TryAdd(field, text))
            {
                return null;
            }
        }

        var server = host.Contains(':') ? "[" + host.Trim('[', ']') + "]" : host;
        var portText = port.ToString(CultureInfo.InvariantCulture);
        var endpoint = $"{Vmess}{id:D}@{server}:{portText}";
        var uri = QueryHelpers.AddQueryString(endpoint, parameters);
        if (title.Length > 0)
        {
            uri += "#" + Uri.EscapeDataString(title);
        }
        return Uri.TryCreate(uri, UriKind.Absolute, out var result) ? result : null;

        string Text(string name) => fields.TryGetValue(name, out var value) ? value.ToString() : string.Empty;
    }
}
