using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Awg.Client;

public static partial class ClientLink
{
    /// <summary>
    /// Обновляет маршруты файла и оболочки vpn.
    /// </summary>
    public static string WithRoutes(string link, IReadOnlyList<string>? addresses) =>
        RewriteNetwork(link, addresses, false);

    public static string WithoutNetwork(string link) => RewriteNetwork(link, null, true);

    private static string RewriteNetwork(
        string link,
        IReadOnlyList<string>? addresses,
        bool detachDns)
    {
        if (!link.StartsWith(Scheme, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Expected an Amnezia configuration.");
        }

        var encoded = link.AsSpan(Scheme.Length);
        if (!Base64Url.IsValid(encoded))
        {
            throw new InvalidDataException("Invalid Amnezia encoding.");
        }
        var packed = Base64Url.DecodeFromChars(encoded);
        if (packed.Length < 5)
        {
            throw new InvalidDataException("Missing Amnezia configuration.");
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(packed);
        if (length is <= 0 or > 16 * 1024 * 1024)
        {
            throw new InvalidDataException("Invalid Amnezia configuration length.");
        }
        var count = packed.Length - 4;
        using var buffer = new MemoryStream(packed, 4, count, writable: false);
        using var compressed = new ZLibStream(buffer, CompressionMode.Decompress);
        var data = new byte[length];
        compressed.ReadExactly(data);
        if (compressed.ReadByte() != -1 || JsonNode.Parse(data) is not JsonObject document)
        {
            throw new InvalidDataException("Invalid Amnezia configuration.");
        }

        if (document["containers"] is not JsonArray { Count: > 0 } containers || containers[0] is not JsonObject container)
        {
            throw new InvalidDataException("Missing Amnezia container.");
        }
        var type = document["defaultContainer"] as JsonValue;
        if (type is null || !type.TryGetValue<string>(out var protocol))
        {
            throw new InvalidDataException("Missing Amnezia protocol.");
        }
        var key = protocol == Obfuscated ? "awg" : "wireguard";
        if (container[key] is not JsonObject config || config["last_config"] is not JsonValue dataField
            || !dataField.TryGetValue<string>(out var original) || JsonNode.Parse(original) is not JsonObject last
            || last["config"] is not JsonValue body || !body.TryGetValue<string>(out var text))
        {
            throw new InvalidDataException("Missing peer configuration.");
        }

        var lines = text.Split('\n');
        var peer = Array.IndexOf(lines, "[Peer]");
        var index = Array.FindIndex(lines, line => line.StartsWith("AllowedIPs =", StringComparison.Ordinal));
        if (peer < 0 || index <= peer && !detachDns)
        {
            throw new InvalidDataException("Missing peer routes.");
        }

        var list = addresses is null ? string.Empty : string.Join(", ", addresses);
        if (detachDns)
        {
            lines = WithoutNetworkLines(lines, peer);
            document.Remove("dns1");
            document.Remove("dns2");
        }
        else
        {
            lines[index] = addresses is null ? "# ag-routes: hello" : $"AllowedIPs = {list}";
        }
        last["config"] = string.Join('\n', lines);
        last["allowed_ips"] = Listed(list);
        config["last_config"] = last.ToJsonString(Plain);
        var json = document.ToJsonString(Plain);
        var bytes = Encoding.UTF8.GetBytes(json);
        var result = Packed(bytes);
        return Scheme + Base64Url.EncodeToString(result);
    }

    private static string[] WithoutNetworkLines(string[] lines, int peer)
    {
        const string external = "# ag-routes: hello";
        var head = lines.Take(peer).Where(line => !line.StartsWith("DNS =", StringComparison.Ordinal));
        var settings = lines.Skip(peer + 1).Where(line =>
            line != external && !line.StartsWith("AllowedIPs =", StringComparison.Ordinal));
        return [.. head, lines[peer], external, .. settings];
    }
}
