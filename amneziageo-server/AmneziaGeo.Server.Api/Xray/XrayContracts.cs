using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayInventory
{
    Task<IReadOnlyList<XrayInbound>> ListInboundsAsync(CancellationToken ct);
    Task<IReadOnlyList<XrayHostGroup>> ListHostsAsync(CancellationToken ct, string? panelId = null);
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
        string? expectedRevision,
        CancellationToken ct);
}

internal interface IXraySubscriptionPolicy
{
    Task<XraySubscriptionAccess> ReadAccessAsync(
        XrayClientIdentity identity,
        string? device,
        CancellationToken ct,
        bool preview = false);
}

internal sealed record XraySubscriptionAccess(bool Allowed, IReadOnlySet<string>? HostIds);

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
internal sealed record XrayHostGroup(
    string Id, int[] InboundIds, string[] Addresses, int Port, bool Disabled,
    bool Hidden = false, int SortOrder = 0, string Remark = "", XrayHostOptions? Options = null);
internal sealed record XrayHostOptions(
    string Security, string Sni, string Host, string Path, string Fingerprint, string Alpn, bool AddressSni, bool EmptySni);
internal sealed record XrayClient(string Email, bool Enabled);
internal sealed record XrayClientCreate(
    Guid OperationId, int InboundId, string InboundTag, Guid Credential, string? PanelId = null,
    string? ProviderEmail = null, bool AttachExisting = false)
{
    internal bool RemoveAccount { get; init; }
    internal Guid? PersonalBindingId { get; init; }
}
internal sealed record XrayClientIdentity(string PanelId, string Email, Guid Credential);
internal sealed record XrayClientPolicy(
    bool Enabled,
    long ExpiryTime,
    long TrafficLimit,
    int IpLimit,
    string Group,
    int? LimitHwid = null,
    string[]? HostIds = null);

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
