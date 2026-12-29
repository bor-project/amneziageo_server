namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayProfileTemplate
{
    internal static long? TemplateId(IConfiguration configuration, Guid profile)
    {
        var key = $"XrayHello:Profiles:{profile:D}:TemplateId";
        return long.TryParse(configuration[key], out var template) && template >= 0 ? template : null;
    }
}
