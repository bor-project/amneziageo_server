using System.Text.Json;

namespace AmneziaGeo.Server.Subscriptions;

public sealed record MixedRoutingSnapshot(
    MixedProfileData[] Profiles,
    JsonElement[] Presets,
    JsonElement? Sources)
{
    public MixedRoutingSnapshot? For(IEnumerable<string> members)
    {
        var accepted = members.ToHashSet(StringComparer.Ordinal);
        var profiles = Profiles.Where(profile => accepted.Contains(profile.Id)).ToArray();
        if (profiles.Length == 0)
        {
            return null;
        }

        var assigned = profiles.SelectMany(profile => profile.Presets).ToHashSet(StringComparer.Ordinal);
        var presets = Presets.Where(preset => PresetId(preset) is { } id && assigned.Contains(id)).ToArray();
        var sources = presets.Length == 0 ? null : Sources;
        return new MixedRoutingSnapshot(profiles, presets, sources);
    }

    public bool IsValidFor(IReadOnlyCollection<string> members)
    {
        if (Profiles is not { Length: > 0 } profiles || profiles.Length > members.Count
            || Presets is null || Sources is { } sources
            && (sources.ValueKind != JsonValueKind.Object || !sources.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array))
        {
            return false;
        }

        var remaining = members.ToHashSet(StringComparer.Ordinal);
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (profile is null || !remaining.Remove(profile.Id) || profile.Presets is null
                || profile.Presets.Any(string.IsNullOrWhiteSpace)
                || profile.Presets.Distinct(StringComparer.Ordinal).Count() != profile.Presets.Length
                || profile.Routes is { } routes && (routes.Addresses is null || routes.Dns is null || routes.Pools is null
                    || routes.Addresses.Any(string.IsNullOrWhiteSpace) || routes.Dns.Any(string.IsNullOrWhiteSpace)
                    || routes.Pools.Any(string.IsNullOrWhiteSpace)))
            {
                return false;
            }

            assigned.UnionWith(profile.Presets);
        }

        foreach (var preset in Presets)
        {
            if (preset.ValueKind != JsonValueKind.Object || !preset.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String || id.GetString() is not { } key || !assigned.Remove(key))
            {
                return false;
            }
        }

        return assigned.Count == 0;
    }

    private static string? PresetId(JsonElement preset) =>
        preset.ValueKind == JsonValueKind.Object && preset.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
}

public sealed record MixedProfileData(
    string Id,
    MixedRouteData? Routes,
    string[] Presets,
    bool PresetsOnly);

public sealed record MixedRouteData(
    bool OnDemand,
    string[] Addresses,
    string[] Dns,
    bool FakeDns,
    string[] Pools);
