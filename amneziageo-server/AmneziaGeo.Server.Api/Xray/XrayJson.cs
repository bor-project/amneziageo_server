using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayJson
{
    public static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    public static string String(JsonElement value, string name)
    {
        var item = Field(value, name);
        return item.ValueKind == JsonValueKind.String ? item.GetString()! : string.Empty;
    }

    public static bool Flag(JsonElement value, string name) => Field(value, name).ValueKind == JsonValueKind.True;

    public static int Number(JsonElement value, string name)
    {
        var item = Field(value, name);
        return item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var number) ? number : 0;
    }

    public static IReadOnlyList<JsonElement> List(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => [.. value.EnumerateArray()],
        JsonValueKind.Null => [],
        _ => throw new XrayFailure("xray-response")
    };
}
