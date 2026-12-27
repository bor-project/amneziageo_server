using System.Globalization;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayPublication
{
    internal static string[] Build(
        XrayInterfaceEntity binding,
        XrayInterfaceSnapshot row,
        IReadOnlyList<XrayHostGroup> hosts,
        string panelHost,
        string name,
        Guid credential,
        bool subscription,
        bool allowDirect = true,
        bool local = false)
    {
        var links = new List<string>();
        var host = local ? row.Fields.PublishedHost : binding.PublishedHost;
        var port = (local ? row.Fields.PublishedPort : binding.PublishedPort) ?? row.Inbound.Port;
        var address = host.Length > 0 ? host : panelHost;
        var sites = hosts.Where(host => host.InboundIds.Contains(row.Inbound.Id)).ToArray();
        if (allowDirect && (host.Length > 0 || sites.Length == 0))
        {
            var link = XrayConfigLink.Build(row, credential, address, port, name);
            Add(link);
        }

        var enabled = sites.Where(site => !site.Disabled && (!subscription || !site.Hidden))
            .OrderBy(site => site.SortOrder).ThenBy(site => site.Remark, StringComparer.Ordinal).ThenBy(site => site.Id, StringComparer.Ordinal);
        foreach (var site in enabled)
        {
            var title = site.Remark.Length > 0 ? name + " · " + site.Remark : name;
            var defaultPort = site.Port > 0 ? site.Port : port;
            foreach (var location in site.Addresses)
            {
                var (target, targetPort) = Location(location, address, defaultPort);
                var link = XrayConfigLink.Build(row, credential, target, targetPort, title, site.Options);
                Add(link);
            }
        }

        return [.. links.Distinct(StringComparer.Ordinal)];

        void Add(string? link)
        {
            if (link is not null)
            {
                links.Add(link);
            }
        }
    }

    internal static (string Address, int Port) Location(string location, string defaultAddress, int defaultPort)
    {
        var text = location.Trim();
        var firstColon = text.IndexOf(':');
        var colon = text.LastIndexOf(':');
        var hasPort = colon >= 0 && (firstColon == colon || text[colon - 1] == ']');
        if (!hasPort)
        {
            return (text.Length == 0 ? defaultAddress : text, defaultPort);
        }

        var digits = text.AsSpan(colon + 1);
        var valid = int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var port);
        var address = colon == 0 ? defaultAddress : text[..colon];
        return (address, valid ? port : -1);
    }
}
