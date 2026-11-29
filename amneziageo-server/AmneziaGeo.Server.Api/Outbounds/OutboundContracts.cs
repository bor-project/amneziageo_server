using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;

namespace AmneziaGeo.Server.Api.Outbounds;

/// <summary>
/// What the probes of an outbound came to, as the interface reads it.
/// </summary>
public sealed record OutboundProbeBody(bool IsReached, int Falls, DateTimeOffset At)
{
    public string Health { get; init; } = "unknown";

    public int Attempts { get; init; }

    public int Missed { get; init; }

    public DateTimeOffset? LastSuccess { get; init; }
}

/// <summary>
/// What the host holds for an outbound, as the interface reads it.
/// </summary>
public sealed record OutboundStateBody(
    bool HasLink,
    string Endpoint,
    DateTimeOffset? LastHandshake,
    ulong? RxBytes,
    ulong? TxBytes,
    bool IsAlive,
    string Fault,
    bool Carries,
    OutboundProbeBody? Probe);

/// <summary>
/// An outbound as the interface reads it.
/// </summary>
public sealed record OutboundResponse(
    long Id,
    string Name,
    string Kind,
    int Position,
    bool IsEnabled,
    string Host,
    int Port,
    string Proxy,
    string PublicKey,
    string PeerKey,
    string? PrivateKey,
    string? PresharedKey,
    string[] Address,
    int Mtu,
    int Keepalive,
    string Probe,
    int ProbeEvery,
    bool ClosePrivate,
    long Mark,
    int Table,
    ObfuscationBody Obfuscation,
    OutboundStateBody? State,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc)
{
    public long? ParentId { get; init; }

    public long? ProxyId { get; init; }

    public bool HasProxyToken { get; init; }

    public IReadOnlyList<string>? SuggestedDns { get; init; }

    public IReadOnlyList<string> Dns { get; init; } = [];
}

/// <summary>
/// An outbound as the interface sends it.
/// </summary>
public sealed record OutboundRequest(
    string? Name,
    string? Kind,
    bool IsEnabled,
    string? Host,
    int Port,
    string? Proxy,
    string? PrivateKey,
    string? PeerKey,
    string? PresharedKey,
    string[]? Address,
    int Mtu,
    int Keepalive,
    string? Probe,
    int ProbeEvery,
    bool? ClosePrivate,
    ObfuscationBody? Obfuscation,
    IReadOnlyList<long>? Balancers = null,
    IReadOnlyList<long>? Rules = null,
    IReadOnlyList<string>? Dns = null,
    long? ParentId = null,
    long? ProxyId = null,
    string? ProxyToken = null,
    IReadOnlyList<RouteLink>? RuleLinks = null);

/// <summary>
/// A client configuration the interface sends to be read into an outbound.
/// </summary>
public sealed record OutboundImportRequest(string? Name, string? Config);

/// <summary>
/// Where an outbound is moved to.
/// </summary>
public sealed record OutboundMoveRequest(bool Up, long? TargetId = null);

/// <summary>
/// Whether an outbound is turned on.
/// </summary>
public sealed record OutboundSwitchRequest(bool? On);

/// <summary>
/// Turns outbounds between the shape the panel holds and the shape the interface reads.
/// </summary>
public static class OutboundAnswers
{
    /// <summary>
    /// Describes an outbound as the interface reads it, with the keys only for a caller that changes it.
    /// </summary>
    public static OutboundResponse Outbound(OutboundConfig outbound, OutboundState? state, bool secrets)
    {
        ArgumentNullException.ThrowIfNull(outbound);

        return new OutboundResponse(
            outbound.Id,
            outbound.Name,
            outbound.Kind,
            outbound.Position,
            outbound.IsEnabled,
            outbound.Host,
            outbound.Port,
            outbound.Proxy,
            outbound.PublicKey,
            outbound.PeerKey,
            secrets ? outbound.PrivateKey : null,
            secrets ? outbound.PresharedKey : null,
            [.. outbound.Address],
            outbound.Mtu,
            outbound.Keepalive,
            outbound.Probe,
            outbound.ProbeEvery,
            outbound.ClosePrivate,
            outbound.Mark,
            outbound.Table,
            ConfigAnswers.Obfuscation(outbound.Obfuscation, secrets),
            state is null ? null : State(state),
            outbound.CreatedUtc,
            outbound.UpdatedUtc)
        {
            Dns = outbound.Dns,
            ParentId = outbound.ParentId,
            ProxyId = outbound.ProxyId,
            HasProxyToken = secrets && outbound.ProxyToken.Length > 0,
        };
    }

    /// <summary>
    /// Describes what the host holds for an outbound.
    /// </summary>
    public static OutboundStateBody State(OutboundState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new OutboundStateBody(
            state.HasLink,
            state.Endpoint,
            state.LastHandshake,
            state.Counted ? state.RxBytes : null,
            state.Counted ? state.TxBytes : null,
            state.IsAlive,
            state.Fault,
            state.Carries,
            Probe(state.Probe));
    }

    /// <summary>
    /// Describes what the probes of an outbound came to.
    /// </summary>
    public static OutboundProbeBody? Probe(ProbeReading? reading) =>
        reading is null ? null : new OutboundProbeBody(reading.IsReached, reading.Falls, reading.At)
        {
            Health = reading.Health,
            Attempts = reading.Attempts,
            Missed = reading.Missed,
            LastSuccess = reading.LastSuccess,
        };

    /// <summary>
    /// Reads the outbound an interface sends.
    /// </summary>
    public static OutboundConfig Draft(OutboundRequest request, OutboundConfig? held = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        return new OutboundConfig
        {
            Name = (request.Name ?? string.Empty).Trim(),
            Kind = (request.Kind ?? OutboundKind.Local).Trim(),
            IsEnabled = request.IsEnabled,
            Host = (request.Host ?? string.Empty).Trim(),
            Port = request.Port,
            ParentId = held?.ParentId ?? request.ParentId,
            ProxyId = request.ProxyId,
            ProxyToken = request.ProxyId is not null
                ? request.ProxyToken?.Trim() ?? (request.ProxyId == held?.ProxyId ? held?.ProxyToken : null) ?? string.Empty
                : string.Empty,
            Proxy = request.ProxyId is null ? (request.Proxy ?? string.Empty).Trim() : string.Empty,
            PrivateKey = (request.PrivateKey ?? string.Empty).Trim(),
            PeerKey = (request.PeerKey ?? string.Empty).Trim(),
            PresharedKey = (request.PresharedKey ?? string.Empty).Trim(),
            Address = request.Address ?? [],
            Dns = request.Dns ?? held?.Dns ?? [],
            Mtu = request.Mtu,
            Keepalive = request.Keepalive,
            Probe = (request.Probe ?? string.Empty).Trim(),
            ProbeEvery = request.ProbeEvery,
            ClosePrivate = request.ClosePrivate ?? true,
            Obfuscation = ConfigAnswers.Settings(request.Obfuscation),
        };
    }
}
