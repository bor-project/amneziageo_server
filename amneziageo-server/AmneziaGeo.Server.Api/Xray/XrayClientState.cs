using System.Text.Json;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayClientTraffic(long Upload, long Download, bool Enabled, long BlockedUntil = 0);

internal static class XrayClientState
{
    internal static string Revision(XrayClientPolicy policy)
    {
        var current = policy with { LimitHwid = policy.LimitHwid ?? 0 };
        var payload = JsonSerializer.Serialize(current);
        return ConfigDraftStore.PayloadRevision(payload);
    }

    internal static XrayClientPolicy Policy(JsonElement member)
    {
        var enabled = XrayJson.Flag(member, "enable");
        var expiry = Number(member, "expiryTime");
        var trafficLimit = Number(member, "totalGB");
        var ipLimit = XrayJson.Number(member, "limitIp");
        var group = XrayJson.String(member, "group");
        var devices = XrayJson.Number(member, "limitHwid");
        var hosts = XrayJson.Field(member, "hostIds");
        var allowed = hosts.ValueKind == JsonValueKind.Array
            ? hosts.EnumerateArray().Select(id => id.ToString()).ToArray()
            : null;
        return new XrayClientPolicy(enabled, expiry, trafficLimit, ipLimit, group, devices, allowed);
    }

    internal static JsonElement Member(XrayInterfaceSnapshot row, string email)
    {
        var list = XrayJson.Field(row.Settings, "clients");
        return list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().FirstOrDefault(member => IsEmail(member, email))
            : default;
    }

    internal static bool IsEmail(JsonElement member, string email)
    {
        var saved = XrayJson.String(member, "email");
        return string.Equals(saved, email, StringComparison.OrdinalIgnoreCase);
    }

    internal static XrayClientTraffic? Traffic(IEnumerable<XrayInterfaceSnapshot> rows, string email)
    {
        foreach (var row in rows.Where(row => row.Inbound.Local))
        {
            var stats = XrayJson.Field(row.Data, "clientStats");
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
                var enabled = XrayJson.Flag(traffic, "enable");
                var blockedUntil = Number(traffic, "blockedUntil");
                return new XrayClientTraffic(upload, download, enabled, blockedUntil);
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
        if (traffic is not null && traffic.BlockedUntil > now)
        {
            return "ip-limited";
        }
        return traffic?.Enabled == false || policy.TrafficLimit > 0 && traffic is null ? "unavailable" : "active";
    }

    private static long Number(JsonElement item, string name)
    {
        var value = XrayJson.Field(item, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : 0;
    }
}
