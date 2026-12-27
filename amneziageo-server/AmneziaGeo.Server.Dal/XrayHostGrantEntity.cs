namespace AmneziaGeo.Server.Dal;

public sealed class XrayHostGrantEntity
{
    public Guid ClientId { get; set; }
    public string HostId { get; set; } = string.Empty;
    public int Position { get; set; }
    public int? InboundId { get; set; }
}
