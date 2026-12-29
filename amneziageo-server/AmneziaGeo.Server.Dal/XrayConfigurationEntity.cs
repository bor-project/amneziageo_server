namespace AmneziaGeo.Server.Dal;

public sealed class XrayConfigurationEntity
{
    public Guid Id { get; set; }
    public Guid InterfaceId { get; set; }
    public Guid ClientId { get; set; }
    public XrayClientEntity Client { get; set; } = null!;
    public string? DisplayName { get; set; }
    public bool PreserveProviderEmail { get; set; }
    public bool Ready { get; set; }
    public long Upload { get; set; }
    public long Download { get; set; }
}
