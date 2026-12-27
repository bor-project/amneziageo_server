using System.Text.Json.Nodes;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayOutboundProfile(string Host, int Port, string Transport, JsonObject Outbound)
{
    public override string ToString() => $"{Host}:{Port} ({Transport})";

    internal static XrayOutboundProfile? Read(string? link)
    {
        if (link is null)
        {
            return null;
        }
        var (source, _) = XrayHelloLinks.Split(link);
        var uri = XrayProfileLink.Address(source);
        var profile = uri is null ? null : XrayProfileExport.Parse(uri);
        return profile is null ? null : new XrayOutboundProfile(profile.Host, profile.Port, profile.Transport, profile.Outbound);
    }

    internal static string Build(OutboundConfig connection, XrayOutboundProfile profile)
    {
        var tun = new JsonObject { ["name"] = connection.Name, ["mtu"] = connection.Mtu };
        var inbound = new JsonObject { ["protocol"] = "tun", ["tag"] = "tunnel", ["settings"] = tun };
        var outbound = profile.Outbound.DeepClone();
        var document = new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "none" },
            ["inbounds"] = new JsonArray(inbound),
            ["outbounds"] = new JsonArray(outbound),
        };
        return document.ToJsonString();
    }
}
