using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayRouteDns
{
    internal const string Tag = "amneziageo-routing-names";

    internal static bool Owned(JsonObject template) =>
        XrayRouteBuilder.Property(template["dns"], "tag") == Tag;

    internal static JsonObject Redirect(IPEndPoint endpoint)
    {
        var address = endpoint.Address.ToString();
        var addresses = new JsonArray(address);
        var port = endpoint.Port.ToString(CultureInfo.InvariantCulture);
        var allow = new JsonObject { ["action"] = "allow", ["network"] = "tcp,udp", ["ip"] = addresses, ["port"] = port };
        var deny = new JsonObject { ["action"] = "block", ["delay"] = "0" };
        var firewall = new JsonArray(allow, deny);
        return new JsonObject { ["redirect"] = endpoint.ToString(), ["firewall"] = firewall };
    }

    internal static void Bind(JsonObject template, string resolver)
    {
        var address = "tcp+local://" + resolver;
        template["dns"] = new JsonObject
        {
            ["tag"] = Tag,
            ["servers"] = new JsonArray(address),
            ["disableCache"] = true
        };
        if (template["outbounds"] is not JsonArray outbounds)
        {
            return;
        }
        foreach (var outbound in outbounds.OfType<JsonObject>())
        {
            var name = XrayRouteBuilder.Property(outbound, "tag");
            if (name == XrayRouteBuilder.Dns)
            {
                var endpoint = IPEndPoint.Parse(resolver);
                outbound["settings"] = Redirect(endpoint);
            }
            else if (name == "direct" && outbound["settings"] is null
                && XrayRouteBuilder.Property(outbound, "protocol") == "freedom")
            {
                outbound["settings"] = new JsonObject { ["targetStrategy"] = "ForceIP" };
            }
        }
    }

    internal static void Remove(JsonObject template, JsonArray outbounds)
    {
        if (!Owned(template))
        {
            return;
        }
        template.Remove("dns");
        foreach (var outbound in outbounds.OfType<JsonObject>())
        {
            if (XrayRouteBuilder.Property(outbound, "tag") == "direct"
                && XrayRouteBuilder.Property(outbound, "protocol") == "freedom"
                && outbound["settings"] is JsonObject { Count: 1 } settings
                && XrayRouteBuilder.Property(settings, "targetStrategy") == "ForceIP")
            {
                outbound.Remove("settings");
            }
        }
    }
}
