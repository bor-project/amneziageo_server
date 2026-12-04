using AmneziaGeo.Server.Awg.Client;

namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// Provides the current feed and device access for a subscription.
/// </summary>
public interface ISubscriptionSource
{
    /// <summary>
    /// Reads the current feed.
    /// </summary>
    Task<ClientFeed?> ReadAsync(string id, string host, CancellationToken ct);

    /// <summary>
    /// Checks membership by public key.
    /// </summary>
    Task<bool> HasKeyAsync(string id, string publicKey, CancellationToken ct);
}
