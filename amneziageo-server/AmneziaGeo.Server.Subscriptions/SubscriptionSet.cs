using System.Text;
using AmneziaGeo.Server.Awg.Client;

namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// A VLESS profile and its ordered connection addresses.
/// </summary>
public sealed record XraySubscriptionMember(
    Guid Id,
    string Name,
    IReadOnlyList<string> Links,
    DateTimeOffset? ExpiresAt = null)
{
    internal string MemberId => "xray-" + Id.ToString("D");

    internal string Body() => Body(Links, encode: false);

    internal static string Body(IEnumerable<string> links, bool encode)
    {
        var lines = string.Join('\n', links);
        return encode ? Convert.ToBase64String(Encoding.UTF8.GetBytes(lines)) : lines;
    }

    internal static bool IsId(string id) =>
        id.StartsWith("xray-", StringComparison.Ordinal)
        && Guid.TryParseExact(id.AsSpan(5), "D", out var parsed)
        && parsed != Guid.Empty
        && id.AsSpan(5).SequenceEqual(parsed.ToString("D"));

    /// <summary>
    /// Reads the endpoint of a VLESS profile.
    /// </summary>
    public static Uri? VlessAddress(string? link) =>
        link is { Length: > 8 and <= 8192 } && link.StartsWith("vless://", StringComparison.Ordinal)
        && !link.Any(char.IsWhiteSpace) && !link.Any(char.IsControl)
        && Uri.TryCreate(link, UriKind.Absolute, out var address)
        && address.HostNameType != UriHostNameType.Unknown && address.Port is > 0 and <= 65535
        && Guid.TryParseExact(address.UserInfo, "D", out var credential) && credential != Guid.Empty
            ? address : null;
}

/// <summary>
/// Reads a consistent revision of both protocols.
/// </summary>
public interface ISubscriptionSetSource
{
    Task<SubscriptionSet?> ReadSetAsync(string id, string host, CancellationToken ct);

    Task<SubscriptionSet?> ReadSetAsync(
        string id,
        string host,
        XraySubscriptionQuery query,
        CancellationToken ct) => ReadSetAsync(id, host, ct);
}

/// <summary>
/// A subscription's protocol views and optional publication order.
/// </summary>
public sealed record SubscriptionSet(
    ClientFeed? Awg,
    XraySubscription? Xray,
    IReadOnlyList<string>? Order = null)
{
    internal static IReadOnlyList<T> Ordered<T>(IReadOnlyList<T> items, IReadOnlyList<string>? order, Func<T, string> memberId)
    {
        if (order is not { Count: > 0 })
        {
            return items;
        }

        var byId = items.ToDictionary(memberId, StringComparer.Ordinal);
        return [.. order.Where(byId.ContainsKey).Select(id => byId[id])];
    }
}
