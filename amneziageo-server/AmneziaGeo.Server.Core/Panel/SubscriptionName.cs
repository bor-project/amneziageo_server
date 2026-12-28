namespace AmneziaGeo.Server.Core.Panel;

/// <summary>
/// Formats personal subscription titles.
/// </summary>
public static class SubscriptionName
{
    public const string Default = "{HOST}-{CLIENT}";

    public const int MaxLength = 128;

    public static readonly IReadOnlyList<string> Keys = ["HOST", "CLIENT", "ID"];

    public static IReadOnlyList<string> Unknown(string template) => NamePattern.Unknown(template, Keys);

    public static IReadOnlyDictionary<string, string> Values(string host, string client, Guid ownerId) =>
        new Dictionary<string, string>
        {
            ["HOST"] = host,
            ["CLIENT"] = client,
            ["ID"] = ownerId.ToString("D"),
        };

    public static string Fill(
        string template,
        string host,
        string client,
        Guid ownerId)
    {
        ArgumentNullException.ThrowIfNull(template);
        var values = Values(host, client, ownerId);
        var pattern = string.IsNullOrWhiteSpace(template) ? Default : template;
        var title = NamePattern.Fill(pattern, values, Keys);
        if (title.Length == 0)
        {
            title = NamePattern.Fill("{CLIENT}", values, Keys);
        }

        var text = title.Length == 0 ? values["ID"] : title;
        return NamePattern.Limit(text, SubscriptionRules.MaxTitleLength);
    }
}
