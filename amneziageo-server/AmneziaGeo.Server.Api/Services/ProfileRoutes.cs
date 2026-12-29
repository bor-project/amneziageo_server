using System.Text.Json.Serialization;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Services;

internal sealed record ProfileRoutes(
    string State,
    string Source,
    DateTimeOffset Updated,
    string Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Addresses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Dns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FakeDns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Pools = null)
{
    internal const string Header = "X-AmneziaGeo-Routes";
    internal const string Feature = "routes";

    public bool Equals(ProfileRoutes? other) =>
        other is not null && Revision == other.Revision && Updated == other.Updated
        && State == other.State && Source == other.Source && FakeDns == other.FakeDns
        && Addresses.AsSpan().SequenceEqual(other.Addresses)
        && Dns.AsSpan().SequenceEqual(other.Dns)
        && Pools.AsSpan().SequenceEqual(other.Pools);

    public override int GetHashCode() => HashCode.Combine(Revision, Updated, State, Source, FakeDns);

    internal ProfileRoutes Metadata() => this with { Addresses = null, Dns = null, FakeDns = null, Pools = null };

    internal ProfileRoutes Conditional(HttpContext context) =>
        context.Request.Headers[Header] == Revision ? Metadata() : this;

    internal static bool Requested(HttpContext context)
    {
        var value = context.Request.Headers[Header].ToString();
        return value == "v1" || value.Length == 64 && value.All(char.IsAsciiHexDigitLower);
    }

    internal static async Task<ProfileRoutes> PublishAsync(
        ProfileRouteVersions versions,
        string key,
        RouteSet? set,
        bool onDemand,
        CancellationToken ct)
    {
        var state = set is null ? "removed" : "ready";
        var source = onDemand ? "hello" : "inline";
        var addresses = Normalize(set?.Addresses);
        var dns = set?.Dns.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var pools = Normalize(set?.Pools);
        var ranges = string.Join(',', addresses);
        var servers = string.Join(',', dns);
        var subnets = string.Join(',', pools);
        var fake = pools.Length > 0;
        var content = $"{state}\n{source}\n{ranges}\n{servers}\n{(fake ? "1" : "0")}\n{subnets}";
        var revision = SubscriptionAnswer.ConfigRevision(content);
        var updated = await versions.UpdateAsync(key, revision, ct).ConfigureAwait(false);
        return new ProfileRoutes(state, source, updated, revision, addresses, dns, fake, pools);
    }

    private static string[] Normalize(IReadOnlyList<string>? addresses) =>
        addresses?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() ?? [];
}

internal sealed record RouteSet(
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Dns,
    IReadOnlyList<string> Pools);
