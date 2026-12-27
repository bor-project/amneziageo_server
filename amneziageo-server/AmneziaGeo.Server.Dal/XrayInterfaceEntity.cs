namespace AmneziaGeo.Server.Dal;

public sealed class XrayInterfaceEntity
{
    public Guid Id { get; set; }
    public string PanelId { get; set; } = string.Empty;
    public int? InboundId { get; set; }
    public string Tag { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string PublishedHost { get; set; } = string.Empty;
    public int? PublishedPort { get; set; }
    public bool Managed { get; set; }
    public bool CreatedHere { get; set; }
    public string? PendingOperation { get; set; }
    public string? OperationError { get; set; }
}
