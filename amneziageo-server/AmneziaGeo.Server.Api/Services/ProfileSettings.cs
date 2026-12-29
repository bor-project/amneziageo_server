using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Services;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingValue(
    string Id,
    [property: JsonRequired] bool Required,
    string Value)
{
    internal bool ValidFor(string protocol) => Id switch
    {
        "mtu" => Value == "auto" || Value is { Length: 4 }
            && int.TryParse(Value, NumberStyles.None, CultureInfo.InvariantCulture, out var mtu) && mtu is >= 1280 and <= 1500,
        "ipv6" => Value is "auto" or "on" or "off",
        "routing" => Value is "0" or "1",
        "hold" => Value == "1" || !Required && Value == "0",
        "inbound" => protocol == "awg" && Value == "0",
        _ => false
    };

    internal SettingSection Section()
    {
        var flag = Required ? "1" : "0";
        var content = $"{Id}\n1\n{flag}\n{Value}";
        var hash = SubscriptionAnswer.ConfigRevision(content);
        return new SettingSection(Id, 1, Required, hash, Value);
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record ProfileSettings([property: JsonRequired] long Revision, SettingValue[] Sections)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };

    internal bool ValidFor(string protocol) =>
        protocol is "awg" or "xray" && Revision >= 0 && Sections is { Length: <= 5 }
        && Sections.All(item => item is not null && item.ValidFor(protocol))
        && Sections.DistinctBy(item => item.Id, StringComparer.Ordinal).Count() == Sections.Length;

    internal static ProfileSettings Read(string? json, string protocol)
    {
        if (json is null)
        {
            return new ProfileSettings(0, []);
        }

        var settings = JsonSerializer.Deserialize<ProfileSettings>(json, Json);
        if (settings is not { Revision: > 0 } || !settings.ValidFor(protocol))
        {
            throw new InvalidDataException("Invalid client settings.");
        }

        return settings;
    }

    internal string Encode() => JsonSerializer.Serialize(this, Json);

    internal ProfileSettings Next(SettingValue[] replacement)
    {
        var ordered = replacement.OrderBy(section => section.Id, StringComparer.Ordinal).ToArray();
        if (Sections.SequenceEqual(ordered))
        {
            return this;
        }

        var revision = checked(Revision + 1);
        return new ProfileSettings(revision, ordered);
    }
}

internal static class PublishedSettings
{
    internal static ClientSettingsSnapshot? For(
        Guid issuer,
        string profile,
        string protocol,
        string? json)
    {
        if (json is null)
        {
            return null;
        }

        var settings = ProfileSettings.Read(json, protocol);
        var sections = settings.Sections.Select(item => item.Section()).ToArray();
        return new ClientSettingsSnapshot(issuer, profile, protocol, settings.Revision, sections);
    }
}
