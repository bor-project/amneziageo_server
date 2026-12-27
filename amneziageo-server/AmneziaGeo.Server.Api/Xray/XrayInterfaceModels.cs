using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayInterfaceReader
{
    bool OwnsInbounds => false;
    Task<bool> IsCurrentAsync(string panelId, CancellationToken ct) => Task.FromResult(true);
    Task<XrayInterfaceInventory> ReadInterfacesAsync(bool management, CancellationToken ct);
    Task<XrayDependencies> ReadDependenciesAsync(XrayInterfaceInventory inventory, XrayInterfaceSnapshot inbound, CancellationToken ct);
}

internal interface IXrayInterfaceWriter
{
    Task<XrayChange<XrayInbound>> ApplyInterfaceAsync(XrayOperation operation, CancellationToken ct);
}

internal sealed record XrayInterfaceInventory(
    string PanelId,
    string Address,
    string CoreState,
    bool CanCreate,
    bool CanManage,
    IReadOnlyList<XrayInterfaceSnapshot> Inbounds);

internal sealed record XrayInterfaceSnapshot(
    XrayInbound Inbound,
    string Revision,
    XrayInterfaceFields Fields,
    bool Editable,
    bool HasPrivateKey,
    int ClientCount,
    int ActiveClients,
    JsonElement Data,
    JsonElement Settings,
    JsonElement Stream,
    JsonElement Sniffing);

internal sealed record XrayInterfaceFields(
    string Name,
    string Listen,
    int Port,
    string Host,
    string Path,
    string Mode,
    string Target,
    string[] ServerNames,
    string[] ShortIds,
    string? PrivateKey,
    string PublishedHost,
    int? PublishedPort,
    JsonElement? XhttpSettings = null,
    JsonElement? RealitySettings = null,
    JsonElement? Sniffing = null,
    JsonElement? Sockopt = null,
    XrayHostGroup[]? PublishedVariants = null,
    int? SubSortIndex = null,
    bool? ExcludeFromSubscription = null,
    string? Protocol = null,
    string? Transport = null,
    string? Security = null,
    string? Flow = null)
{
    private readonly string? _protocol = Protocol;
    private readonly string? _transport = Transport;
    private readonly string? _security = Security;
    private readonly string? _flow = Flow;

    public string Protocol { get => _protocol ?? "vless"; init => _protocol = value; }
    public string Transport { get => _transport ?? "xhttp"; init => _transport = value; }
    public string Security { get => _security ?? "reality"; init => _security = value; }
    public string Flow { get => _flow ?? ""; init => _flow = value; }

    internal XrayInterfaceFields InheritProtocol(XrayInterfaceFields previous) => this with
    {
        Protocol = _protocol ?? previous.Protocol,
        Transport = _transport ?? previous.Transport,
        Security = _security ?? previous.Security,
        Flow = _flow ?? previous.Flow
    };
}

internal sealed record XrayInterfaceRequest(
    Guid Id,
    string Action,
    string PanelId,
    int? InboundId,
    XrayInterfaceFields? Fields,
    bool? Enabled,
    string? OriginalRevision,
    string? Revision);

internal sealed record XrayOperation(
    Guid Id,
    string Action,
    string PanelId,
    int? InboundId,
    string Tag,
    string? InboundRevision,
    XrayInterfaceFields? Fields,
    bool? Enabled);

internal sealed record XrayDependencies(bool FallBacks, bool Hosts, bool Rules);

internal sealed record XrayInterfacePreview(
    string Revision,
    string Name,
    int Clients,
    int ActiveClients,
    XrayDependencies Dependencies,
    string[] Changes,
    string? Blocked);

internal sealed record XrayInterfaceResult(string State, string? Code, Guid Id);

internal sealed record XrayInterfaceView(
    Guid Id,
    string PanelId,
    int? InboundId,
    string Tag,
    string Name,
    string Mode,
    string? Protocol,
    string? Transport,
    string? Security,
    string? Listen,
    int? Port,
    bool? Enabled,
    bool CanEdit,
    bool CanControl,
    bool CanDelete,
    string PublishedHost,
    int? PublishedPort,
    string? Revision,
    XrayInterfaceFields? Fields,
    bool HasPrivateKey,
    int? Clients,
    string? PendingAction,
    string? OperationError);

internal sealed record XrayInterfaceList(
    string? PanelId,
    string? Address,
    string? CoreState,
    string? Problem,
    bool CanCreate,
    IReadOnlyList<XrayInterfaceView> Items,
    IReadOnlyList<XrayInterfaceView> Available);
