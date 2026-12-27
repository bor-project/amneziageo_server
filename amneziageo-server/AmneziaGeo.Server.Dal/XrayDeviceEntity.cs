namespace AmneziaGeo.Server.Dal;

public sealed class XrayDeviceEntity
{
    public Guid ClientId { get; set; }
    public string DeviceHash { get; set; } = string.Empty;
    public int Position { get; set; }
}
