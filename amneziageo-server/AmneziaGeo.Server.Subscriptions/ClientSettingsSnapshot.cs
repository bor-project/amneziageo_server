using Microsoft.AspNetCore.Http;

namespace AmneziaGeo.Server.Subscriptions;

public sealed record SettingSection(
    string Id,
    int Version,
    bool Required,
    string Hash,
    string Value);

public sealed record ClientSettingsSnapshot(
    Guid Issuer,
    string Profile,
    string Protocol,
    long Revision,
    SettingSection[] Sections)
{
    public const string Header = "X-AG-Settings";
    public const string Feature = "clientSettings";

    public static bool Requested(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Headers[Header] == "v1";
    }
}
