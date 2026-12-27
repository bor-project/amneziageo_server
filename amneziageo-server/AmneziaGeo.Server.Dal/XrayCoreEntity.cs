namespace AmneziaGeo.Server.Dal;

public sealed class XrayCoreEntity
{
    public int Id { get; set; }
    public string Configuration { get; set; } = string.Empty;
    public long Revision { get; set; }
    public string PanelId { get; set; } = string.Empty;
    public int NextId { get; set; } = 1;
    public bool RoutingEnabled { get; set; } = true;
    public string RoutingTemplate { get; set; } = string.Empty;
}
