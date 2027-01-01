using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayProfileRoutes
{
    internal static async Task<ProfileRoutes?> HelloAsync(
        IServiceProvider services,
        Guid profile,
        ClientTemplate? template,
        CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var key = $"xray/{profile:D}";
        var standIns = services.GetService<XrayStandIns>();
        var set = Network(template, profile, standIns);
        if (set is null && !await db.ProfileRouteVersions.AnyAsync(row => row.Id == key, ct).ConfigureAwait(false))
        {
            return null;
        }
        var versions = new ProfileRouteVersions(db);
        return await ProfileRoutes.PublishAsync(versions, key, set, true, ct).ConfigureAwait(false);
    }

    internal static RouteSet? Network(
        ClientTemplate? template,
        Guid configuration,
        XrayStandIns? standIns,
        DnsFiles? server = null)
    {
        if (template is null && server?.Mode is not (DnsChoice.Own or DnsChoice.Network))
        {
            return null;
        }

        var addresses = template?.AllowedIps ?? [];
        if (template?.RoutesByName() == true && standIns?.Available(configuration, template.Id) == true)
        {
            const string resolver = XrayStandIns.Resolver + "/32";
            var ranges = new List<string>(addresses) { resolver, XrayStandIns.Range };
            var dns = new[] { XrayStandIns.Resolver };
            var pools = new[] { XrayStandIns.Range };
            return new RouteSet(ranges, dns, pools);
        }

        var servers = template?.DnsMode switch
        {
            DnsChoice.Own => template.Dns,
            null or DnsChoice.Auto when server?.Mode == DnsChoice.Own => server.Servers,
            _ => []
        };
        return new RouteSet(addresses, servers, []);
    }
}
