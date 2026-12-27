namespace AmneziaGeo.Server.Dal;

public sealed class XrayClientPolicyEntity
{
    public Guid ClientId { get; set; }
    public int Position { get; set; }
    public bool Enabled { get; set; }
    public long ExpiryTime { get; set; }
    public long TrafficLimit { get; set; }
    public int IpLimit { get; set; }
    public string Group { get; set; } = string.Empty;
    public int? LimitHwid { get; set; }
    public long Upload { get; set; }
    public long Download { get; set; }
    public long BlockedUntil { get; set; }
}
