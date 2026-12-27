using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayClientTraffic(long Upload, long Download, bool Enabled);

internal static class XrayClientState
{
    internal static XrayClientPolicy Policy(JsonElement member)
    {
        var enabled = XuiJson.Flag(member, "enable");
        var expiry = Number(member, "expiryTime");
        var trafficLimit = Number(member, "totalGB");
        var ipLimit = XuiJson.Number(member, "limitIp");
        var group = XuiJson.String(member, "group");
        return new XrayClientPolicy(enabled, expiry, trafficLimit, ipLimit, group);
    }

    internal static JsonElement Member(XrayInterfaceSnapshot row, string email)
    {
        var list = XuiJson.Field(row.Settings, "clients");
        return list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().FirstOrDefault(member => IsEmail(member, email))
            : default;
    }

    internal static bool IsEmail(JsonElement member, string email)
    {
        var saved = XuiJson.String(member, "email");
        return string.Equals(saved, email, StringComparison.OrdinalIgnoreCase);
    }

    internal static XrayClientTraffic? Traffic(IEnumerable<XrayInterfaceSnapshot> rows, string email)
    {
        foreach (var row in rows.Where(row => row.Inbound.Local))
        {
            var stats = XuiJson.Field(row.Data, "clientStats");
            if (stats.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var traffic = stats.EnumerateArray().FirstOrDefault(member => IsEmail(member, email));
            if (traffic.ValueKind == JsonValueKind.Object)
            {
                var up = Number(traffic, "up");
                var down = Number(traffic, "down");
                var upload = Math.Max(0, up);
                var download = Math.Max(0, down);
                var enabled = XuiJson.Flag(traffic, "enable");
                return new XrayClientTraffic(upload, download, enabled);
            }
        }

        return null;
    }

    internal static string Status(XrayClientPolicy policy, XrayClientTraffic? traffic, long now)
    {
        if (!policy.Enabled)
        {
            return "disabled";
        }
        if (policy.ExpiryTime > 0 && policy.ExpiryTime <= now)
        {
            return "expired";
        }
        if (policy.TrafficLimit > 0 && traffic is { } recorded && recorded.Upload >= policy.TrafficLimit - recorded.Download)
        {
            return "spent";
        }
        return traffic?.Enabled == false || policy.TrafficLimit > 0 && traffic is null ? "unavailable" : "active";
    }

    private static long Number(JsonElement item, string name)
    {
        var value = XuiJson.Field(item, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
    }
}
