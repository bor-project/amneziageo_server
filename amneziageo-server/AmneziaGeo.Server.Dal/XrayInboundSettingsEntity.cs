namespace AmneziaGeo.Server.Dal;

public sealed class XrayInboundSettingsEntity
{
    public Guid InterfaceId { get; set; }
    public int Position { get; set; }
    public bool Enabled { get; set; }
    public string Protocol { get; set; } = string.Empty;
    public string Transport { get; set; } = string.Empty;
    public string Security { get; set; } = string.Empty;
    public string Listen { get; set; } = string.Empty;
    public int Port { get; set; }
    public string Options { get; set; } = string.Empty;
    public bool HasVariants { get; set; }
}
