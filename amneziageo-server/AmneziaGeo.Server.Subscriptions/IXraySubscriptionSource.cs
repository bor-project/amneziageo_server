namespace AmneziaGeo.Server.Subscriptions;

public sealed record XraySubscriptionQuery(string? Device, string? MemberId = null)
{
    public Guid? RequiredProfile { get; init; }
    public bool IncludeClientSettings { get; init; }
    public bool IncludeRouting { get; init; }
    public bool IncludeRestrictedRouting { get; init; }
    public bool AmneziaGeo { get; init; }
    public bool DeviceDownload { get; init; }
    public bool DevicePreview { get; init; }
    public bool Connect { get; init; }
    public string? Host { get; init; }
    public Action<string>? Deny { get; init; }
}

/// <summary>
/// Reads Xray links from a subscription.
/// </summary>
public interface IXraySubscriptionSource
{
    /// <summary>
    /// Returns null for an unknown subscription or a feed with unavailable links.
    /// </summary>
    Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct);

    Task<XraySubscription?> ReadXrayAsync(
        string id,
        XraySubscriptionQuery? query,
        CancellationToken ct) => ReadXrayAsync(id, ct);
}

/// <summary>
/// The ordered profiles and availability of the Xray origin.
/// </summary>
public sealed record XraySubscription(IReadOnlyList<XraySubscriptionMember> Members, bool Available = true)
{
    internal string Body(bool encode) => XraySubscriptionMember.Body(
        Members.SelectMany(member => member.Links).Distinct(StringComparer.Ordinal), encode);
}
