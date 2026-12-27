using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayInventory
{
    Task<IReadOnlyList<XrayInbound>> ListInboundsAsync(CancellationToken ct);
    Task<IReadOnlyList<XrayHostGroup>> ListHostsAsync(CancellationToken ct, string? panelId = null);
}

internal interface IXrayInbounds
{
    Task<XrayChange<XrayInbound>> EnsureInboundAsync(XrayInboundCreate request, CancellationToken ct);
    Task<XrayChange<XrayInbound>> SetInboundEnabledAsync(XrayInboundState request, CancellationToken ct);
    Task<XrayChange<XrayInbound>> RenameInboundAsync(XrayInboundName request, CancellationToken ct);
}

internal interface IXrayClients
{
    Task<IReadOnlyList<XrayClient>> ListClientsAsync(int inboundId, CancellationToken ct);
    Task<XrayChange<XrayClient>> EnsureVlessClientAsync(XrayClientCreate request, CancellationToken ct);
    Task<XrayChange<XrayClient>> DetachVlessClientAsync(XrayClientCreate request, CancellationToken ct);
}

internal interface IXrayClientPolicyWriter
{
    Task<XrayChange<XrayClient>> SetPolicyAsync(
        XrayClientIdentity identity,
        XrayClientPolicy policy,
        IReadOnlyDictionary<int, string> inbounds,
        CancellationToken ct);
}

internal interface IXraySubscriptionPolicy
{
    Task<XraySubscriptionAccess> ReadAccessAsync(XrayClientIdentity identity, CancellationToken ct);
}

internal sealed record XraySubscriptionAccess(bool Allowed, IReadOnlySet<string>? HostIds);

internal interface IXrayRuntime
{
    Task<XrayStatus> ReadStatusAsync(CancellationToken ct);
}

internal sealed record XrayStatus(string PanelVersion, string CoreVersion, string CoreState, XrayCapabilities Capabilities);

internal sealed record XrayCapabilities(
    bool Inbounds,
    bool Hosts,
    bool InboundClients,
    bool ClientDirectory,
    bool CreateInbounds,
    bool ManageInbounds,
    bool ManageClients,
    bool RestartCore,
    bool ClientLinks,
    bool SharedRouting);

internal sealed record XrayInbound(int Id, string Tag, string Remark, string Protocol, string Listen, int Port, bool Enabled, bool Local);
internal sealed record XrayInboundCreate(
    Guid OperationId,
    string Remark,
    string Protocol,
    string Listen,
    int Port,
    bool Enabled,
    JsonElement Settings,
    JsonElement StreamSettings,
    JsonElement Sniffing);
internal sealed record XrayInboundState(Guid OperationId, int Id, bool Enabled);
internal sealed record XrayInboundName(Guid OperationId, int Id, string Remark);
internal sealed record XrayHostGroup(
    string Id, int[] InboundIds, string[] Addresses, int Port, bool Disabled,
    bool Hidden = false, int SortOrder = 0, string Remark = "", XrayHostOptions? Options = null);
internal sealed record XrayHostOptions(
    string Security, string Sni, string Host, string Path, string Fingerprint, string Alpn, bool AddressSni, bool EmptySni);
internal sealed record XrayClient(string Email, bool Enabled);
internal sealed record XrayClientCreate(
    Guid OperationId, int InboundId, string InboundTag, Guid Credential, string? PanelId = null,
    string? ProviderEmail = null, bool AttachExisting = false);
internal sealed record XrayClientIdentity(string PanelId, string Email, Guid Credential);
internal sealed record XrayClientPolicy(bool Enabled, long ExpiryTime, long TrafficLimit, int IpLimit, string Group);

internal enum XrayChangeState
{
    Recorded,
    Rejected,
    Unknown,
    Conflict
}

internal sealed record XrayChange<T>(XrayChangeState State, T? Value = null, string? Code = null) where T : class;

internal sealed class XrayFailure : Exception
{
    /// <summary>
    /// ctor
    /// </summary>
    public XrayFailure(string code) : base(code)
    {
        Code = code;
    }

    public string Code { get; }
}
