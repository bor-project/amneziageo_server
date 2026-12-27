namespace AmneziaGeo.Server.Dal;

public sealed class XrayConfigurationEntity
{
    public Guid Id { get; set; }
    public Guid InterfaceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SubscriptionId { get; set; } = string.Empty;
    public string Credential { get; set; } = string.Empty;
    public bool Ready { get; set; }
}
