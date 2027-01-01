using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Awg.Client;

namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// A published configuration and its download address.
/// </summary>
public sealed record ConfigItem(
    string Id,
    string Name,
    DateTimeOffset Updated,
    string Revision,
    bool Default,
    bool Required,
    string Url,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Protocol = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClientSettingsSnapshot? ClientSettings { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Routes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Presets { get; init; }
}

/// <summary>
/// Names files and revisions in the order of the subscription.
/// </summary>
public static class ConfigItems
{
    public static IReadOnlyList<ConfigItem> Of(IReadOnlyList<ClientSheet> sheets, string address)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(address);

        var root = address.TrimEnd('/');
        var items = new List<ConfigItem>(sheets.Count);
        foreach (var sheet in sheets)
        {
            if (sheet.MemberId <= 0 || sheet.Link.Length == 0)
            {
                continue;
            }

            var id = Id(sheet.MemberId);
            var revision = Mark(sheet.Link);
            items.Add(new ConfigItem(id, sheet.Name, sheet.Updated, revision, sheet.Default, sheet.Required, root + "/" + id));
        }

        return items;
    }

    internal static IReadOnlyList<ConfigItem> Of(SubscriptionSet set, string address)
    {
        var items = new List<ConfigItem>();
        if (set.Awg is { } awg)
        {
            var awgItems = Of(awg.Sheets, address);
            items.AddRange(awgItems.Select(item => item with { Protocol = "awg", Url = item.Url + "?format=mixed" }));
        }

        if (set.Xray is { } xray)
        {
            var root = address.TrimEnd('/');
            foreach (var member in xray.Members)
            {
                var body = member.Body();
                var revision = Mark(body);
                var url = root + "/" + member.MemberId;
                var item = new ConfigItem(member.MemberId, member.Name, default, revision, false, false, url, "xray")
                {
                    ClientSettings = member.ClientSettings
                };
                items.Add(item);
            }
        }

        return SubscriptionSet.Ordered(items, set.Order, item => item.Id);
    }

    public static string Mark(string link) => SubscriptionAnswer.ConfigRevision(link);

    public static string Id(long member) => member.ToString(CultureInfo.InvariantCulture);
}
