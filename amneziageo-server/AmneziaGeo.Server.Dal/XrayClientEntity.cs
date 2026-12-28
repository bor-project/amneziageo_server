namespace AmneziaGeo.Server.Dal;

public sealed class XrayClientEntity
{
    public Guid Id { get; set; }
    public Guid? PersonalDeviceId { get; set; }
    public Guid? DelegatedDeviceId { get; set; }
    public string PanelId { get; set; } = string.Empty;
    public string ProviderEmail { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string SubscriptionId { get; set; } = string.Empty;
    public string Credential { get; set; } = string.Empty;
}
