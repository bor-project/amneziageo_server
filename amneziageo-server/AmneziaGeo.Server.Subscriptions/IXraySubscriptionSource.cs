namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// Reads Xray links from a subscription.
/// </summary>
public interface IXraySubscriptionSource
{
    /// <summary>
    /// Returns null for an unknown subscription or a feed with unavailable links.
    /// </summary>
    Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct);
}

/// <summary>
/// The available links and availability of the Xray origin.
/// </summary>
public sealed record XraySubscription(IReadOnlyList<string> Links, bool Available = true);
