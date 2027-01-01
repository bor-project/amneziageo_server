using System.Text.Json.Serialization;
using AmneziaGeo.Server.Awg.Client;

namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// A version of a published subscription.
/// </summary>
public sealed record SubscriptionPublication
{
    public const int LegacyFormat = 1;

    public const int CurrentFormat = 2;

    public int Format { get; init; } = LegacyFormat;

    public string Id { get; init; } = string.Empty;

    public long Version { get; init; }

    public bool IsEnabled { get; init; } = true;

    public IReadOnlyList<ClientSheet> Configs { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<XraySubscriptionMember>? Xray { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Order { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MixedRoutingSnapshot? Routing { get; init; }

    public IReadOnlyList<string> PublicKeys { get; init; } = [];

    public ulong Upload { get; init; }

    public ulong Download { get; init; }

    public ulong Total { get; init; }

    internal bool IsActive(DateTimeOffset now) => IsEnabled && (ExpiresAt is null || ExpiresAt > now);
}
