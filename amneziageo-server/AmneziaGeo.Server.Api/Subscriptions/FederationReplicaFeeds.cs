using System.Buffers.Binary;
using System.Buffers.Text;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Traffic;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class FederationReplicaFeeds(
    FederationStore store,
    ClientStore clients,
    ConfigStore configs,
    SubscriptionState subscriptions,
    SubscriptionFeed feed,
    TrafficLedger ledger)
{
    private const int MaxLinkDocumentLength = 2 * 1024 * 1024;
    private const string LinkScheme = "vpn://";

    private static readonly HashSet<string> InterfaceFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "PrivateKey", "Address", "DNS", "MTU", "Jc", "Jmin", "Jmax", "S1", "S2", "S3", "S4", "H1", "H2", "H3", "H4",
        "I1", "I2", "I3", "I4", "I5", "HeaderProtectionKey", "ContentPaddingAddition", "RekeyAfterTime", "RekeyTimeout",
        "RejectAfterTime", "KeepaliveTimeout", "MaxHandshakeAttempts", "RandomTrailers", "DisableCookies",
    };

    private static readonly HashSet<string> PeerFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "PublicKey", "PresharedKey", "AllowedIPs", "Endpoint", "PersistentKeepalive",
    };
    private static readonly JsonDocumentOptions DocumentOptions = new() { AllowDuplicateProperties = false };

    internal async Task<FederationReplicaDocument[]> BuildAsync(FederationExchangeState state, CancellationToken ct)
    {
        if (!subscriptions.Current.IsEnabled || state.Credentials is not { } link
            || FederationReplicaSync.Direction(state) is not ("send" or "both"))
        {
            return [];
        }

        var grants = await store.GetReplicaGrantsAsync(state.Peer.Id, link.LinkId, ct).ConfigureAwait(false);
        var replicas = new List<FederationReplicaDocument>(grants.Length);
        foreach (var grant in grants)
        {
            var member = await clients.FindAsync(grant.ClientId, ct).ConfigureAwait(false);
            if (member is null || ledger.IsSpent(member)
                || !CryptographicOperations.FixedTimeEquals(grant.SourceTokenHash, RefreshTokenStore.Fingerprint(member.SubscriptionId)))
            {
                continue;
            }

            var endpoint = await configs.FindAsync(member.ConfigId, ct).ConfigureAwait(false);
            if (endpoint is null || !Eligible(member, endpoint))
            {
                continue;
            }

            var body = (await feed.ReplicaAsync(endpoint, member, ct).ConfigureAwait(false)).Body;
            if (!ValidBody(body))
            {
                throw new InvalidDataException("A federated subscription has an invalid or oversized configuration.");
            }

            replicas.Add(new FederationReplicaDocument(Base64Url.EncodeToString(grant.TokenHash), body));
        }

        return [.. replicas];
    }

    internal static bool Eligible(TunnelClient client, ServerConfig endpoint) =>
        client.IsEnabled && endpoint.IsEnabled && client.ConfigId == endpoint.Id
        && ClientRules.IsSubscription(client.SubscriptionId) && Curve25519.IsKey(client.PrivateKey)
        && EligibleHost(endpoint.Host) && Curve25519.IsKey(endpoint.PublicKey) && endpoint.ListenPort is > 0 and <= 65535;

    internal static bool EligibleHost(string host) =>
        !string.IsNullOrWhiteSpace(host) && ConfigRules.CheckHost(host) is null;

    internal static bool ValidBody(string? body)
    {
        if (Link(body) is not { } link)
        {
            return false;
        }

        try
        {
            var packed = Base64Url.DecodeFromChars(link.AsSpan(LinkScheme.Length));
            if (packed.Length <= sizeof(int))
            {
                return false;
            }

            var length = BinaryPrimitives.ReadInt32BigEndian(packed);
            if (length is <= 0 or > MaxLinkDocumentLength)
            {
                return false;
            }

            using var input = new MemoryStream(packed, sizeof(int), packed.Length - sizeof(int), writable: false);
            using var archive = new ZLibStream(input, CompressionMode.Decompress);
            var text = new byte[length];
            try
            {
                archive.ReadExactly(text);
                if (archive.ReadByte() != -1)
                {
                    return false;
                }

                using var document = JsonDocument.Parse(text, DocumentOptions);
                return ValidDocument(document.RootElement);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(text);
            }
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidDataException or JsonException)
        {
            return false;
        }
    }

    internal static string? Link(string? body)
    {
        if (body is not { Length: > 0 and <= FederationReplicaSync.MaxDocumentBytes })
        {
            return null;
        }

        var buffer = new byte[body.Length / 4 * 3];
        if (!Convert.TryFromBase64String(body, buffer, out var length)
            || Convert.ToBase64String(buffer, 0, length) != body)
        {
            return null;
        }

        var link = Encoding.ASCII.GetString(buffer, 0, length);
        return link.Length > LinkScheme.Length
            && link.StartsWith(LinkScheme, StringComparison.Ordinal)
            && !link.Any(char.IsWhiteSpace)
            && Base64Url.IsValid(link.AsSpan(LinkScheme.Length))
                ? link : null;
    }

    private static bool ValidDocument(JsonElement document)
    {
        var container = Text(document, "defaultContainer");
        var protocol = container switch
        {
            "amnezia-awg" => "awg",
            "amnezia-wireguard" => "wireguard",
            _ => null,
        };
        if (protocol is null || !document.TryGetProperty("containers", out var containers)
            || containers.ValueKind != JsonValueKind.Array || containers.GetArrayLength() != 1
            || Text(containers[0], "container") != container
            || !containers[0].TryGetProperty(protocol, out var settings)
            || Text(settings, "last_config") is not { Length: > 0 } json)
        {
            return false;
        }

        using var last = JsonDocument.Parse(json, DocumentOptions);
        var host = Text(last.RootElement, "hostName");
        if (host is null || host != Text(document, "hostName") || !EligibleHost(host)
            || !last.RootElement.TryGetProperty("port", out var port) || port.ValueKind != JsonValueKind.Number
            || !port.TryGetInt32(out var number) || number is <= 0 or > 65535
            || Text(last.RootElement, "config") is not { Length: > 0 } config || !ValidText(config))
        {
            return false;
        }

        var head = ConfigLines.Head(config);
        var peers = ConfigLines.Blocks(config);
        var key = ConfigLines.Value(head, "PrivateKey");
        return Curve25519.IsKey(key) && key == Text(last.RootElement, "client_priv_key")
            && peers.Count == 1 && Curve25519.IsKey(Text(last.RootElement, "server_pub_key"))
            && ConfigLines.Value(peers[0].Values, "PublicKey") == Text(last.RootElement, "server_pub_key");
    }

    private static bool ValidText(string config)
    {
        if (config.Contains('\0'))
        {
            return false;
        }

        var fields = default(HashSet<string>);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in config.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith('#'))
            {
                continue;
            }

            if (fields is null && raw.Equals("[Interface]", StringComparison.OrdinalIgnoreCase))
            {
                fields = InterfaceFields;
                continue;
            }

            if (fields == InterfaceFields && raw.Equals("[Peer]", StringComparison.OrdinalIgnoreCase))
            {
                fields = PeerFields;
                continue;
            }

            var equals = raw.IndexOf('=');
            if (fields is null || equals <= 0)
            {
                return false;
            }

            var key = raw[..equals].Trim();
            if (!fields.Contains(key) || !keys.Add(key))
            {
                return false;
            }
        }

        return fields == PeerFields;
    }

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
