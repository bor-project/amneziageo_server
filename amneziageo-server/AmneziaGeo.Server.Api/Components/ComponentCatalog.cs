using System.Text.Json;

namespace AmneziaGeo.Server.Api.Components;

internal sealed record ComponentStatus(bool Installed, string Kind, string State, bool Autostart)
{
    public static readonly ComponentStatus Missing = new(false, "none", "not installed", false);

    public bool Valid() => Installed
        ? Kind is "package" or "docker" && State is "running" or "stopped" or "unknown"
        : this == Missing;
}

internal sealed record ComponentCatalog(ComponentStatus Updates, ComponentStatus Subscriptions, ComponentStatus Configs)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public static readonly ComponentCatalog Empty = new(ComponentStatus.Missing, ComponentStatus.Missing, ComponentStatus.Missing);

    public static bool Known(string role) => role is "updates" or "subscriptions" or "configs";

    public ComponentStatus Of(string role) => role switch
    {
        "updates" => Updates,
        "subscriptions" => Subscriptions,
        "configs" => Configs,
        _ => ComponentStatus.Missing,
    };

    public static ComponentCatalog Parse(string text)
    {
        var catalog = JsonSerializer.Deserialize<ComponentCatalog>(text, Json);
        if (catalog is null || !catalog.Updates.Valid() || !catalog.Subscriptions.Valid() || !catalog.Configs.Valid())
        {
            throw new JsonException("Invalid component catalog");
        }

        return catalog;
    }
}
