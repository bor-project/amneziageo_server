namespace AmneziaGeo.Server.Dal;

public sealed class XrayVariantEntity
{
    public string Id { get; set; } = string.Empty;
    public Guid InterfaceId { get; set; }
    public int Position { get; set; }
    public string Options { get; set; } = string.Empty;
}
