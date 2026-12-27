using AmneziaGeo.Server.Awg.Config;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Server.Routing.Outbound;

/// <summary>
/// One way out of the host, as the panel holds it.
/// </summary>
public sealed record OutboundConfig
{
    /// <summary>
    /// The number the panel keeps the outbound under.
    /// </summary>
    public long Id { get; init; }

    public long? ParentId { get; init; }

    public long? ProxyId { get; init; }

    public Guid? XrayPeer { get; init; }

    [JsonIgnore]
    public string XrayPeerLink { get; init; } = string.Empty;

    [JsonIgnore]
    public string XrayCredential { get; init; } = string.Empty;

    public bool XrayAllowed { get; init; } = true;

    public string ProxyToken { get; init; } = string.Empty;

    public OutboundProxyLink? ProxyLink { get; init; }

    public OutboundDiscovery Discovery { get; init; } = new();

    public const string ConfiguredProxy = "configured";
    public const string ConflictingProxy = "conflict";

    public string? UsageProxy { get; init; }

    public string? ActiveProxy => (UsageProxy ?? Discovery.Active) is ConfiguredProxy ? null : UsageProxy ?? Discovery.Active;

    public OutboundOffer? OfferedProxy => ActiveProxy is { Length: > 0 } selected
        ? Discovery.Offers.FirstOrDefault(one => one.Id == selected && one.Compatible)
        : null;

    public bool UsesProxy => ActiveProxy is { } active ? active.Length > 0 : OutboundKind.HasProxy(Kind);

    public OutboundProxyLink? CarrierLink => ActiveProxy is null ? ProxyLink : OfferedProxy?.WebSocket;

    public string CarrierToken => ActiveProxy is null ? ProxyToken : OfferedProxy?.Credential ?? string.Empty;

    /// <summary>
    /// The name of the outbound, and of its interface when it carries one.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The way traffic leaves the host.
    /// </summary>
    public string Kind { get; init; } = OutboundKind.Local;

    /// <summary>
    /// Where the outbound stands among the others.
    /// </summary>
    public int Position { get; init; }

    /// <summary>
    /// Whether the outbound is put on the host.
    /// </summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// The address of the server the tunnel goes to.
    /// </summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>
    /// The port of the server the tunnel goes to.
    /// </summary>
    public int Port { get; init; }

    /// <summary>
    /// The wstunnel proxy the tunnel travels through, as a host or a wss:// address.
    /// </summary>
    public string Proxy { get; init; } = string.Empty;

    /// <summary>
    /// The private key of the interface, in base64.
    /// </summary>
    public string PrivateKey { get; init; } = string.Empty;

    /// <summary>
    /// The public key of the interface, in base64.
    /// </summary>
    public string PublicKey { get; init; } = string.Empty;

    /// <summary>
    /// The public key of the server, in base64.
    /// </summary>
    public string PeerKey { get; init; } = string.Empty;

    /// <summary>
    /// The key added on top of the handshake, in base64.
    /// </summary>
    public string PresharedKey { get; init; } = string.Empty;

    /// <summary>
    /// The address ranges the interface carries.
    /// </summary>
    public IReadOnlyList<string> Address { get; init; } = [];

    /// <summary>
    /// Names the default resolvers.
    /// </summary>
    public IReadOnlyList<string> Dns { get; init; } = [];

    /// <summary>
    /// The packet size of the interface, zero when the kernel picks it.
    /// </summary>
    public int Mtu { get; init; }

    /// <summary>
    /// How often an empty packet holds the path to the server open, in seconds.
    /// </summary>
    public int Keepalive { get; init; }

    /// <summary>
    /// Whether the clients are kept out of the private networks behind the tunnel.
    /// </summary>
    public bool ClosePrivate { get; init; } = true;

    /// <summary>
    /// The name server the probe asks, empty when the outbound is not probed.
    /// </summary>
    public string Probe { get; init; } = string.Empty;

    /// <summary>
    /// How often the probe goes out, in seconds.
    /// </summary>
    public int ProbeEvery { get; init; }

    /// <summary>
    /// The obfuscation the tunnel carries.
    /// </summary>
    public ObfuscationSettings Obfuscation { get; init; } = new();

    /// <summary>
    /// Identifies the selected signature profile.
    /// </summary>
    public string? CpsProfile { get; init; }

    /// <summary>
    /// The mark that sends a packet out through this outbound.
    /// </summary>
    public uint Mark { get; init; }

    /// <summary>
    /// The routing table the mark looks the way out up in.
    /// </summary>
    public int Table { get; init; }

    /// <summary>
    /// When the outbound was added.
    /// </summary>
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>
    /// When the outbound was last changed.
    /// </summary>
    public DateTimeOffset UpdatedUtc { get; init; }
}

public sealed record OutboundProxyLink(string Url, string ServerName, string Pin);
