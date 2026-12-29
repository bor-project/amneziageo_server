using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class PersonalRouteDelivery
{
    private readonly AppDbContext _db;
    private readonly ProfileRouteVersions _versions;
    private readonly XrayStandIns? _standIns;

    /// <summary>
    /// ctor
    /// </summary>
    internal PersonalRouteDelivery(
        AppDbContext db,
        XrayStandIns? standIns,
        TimeProvider? clock)
    {
        _db = db;
        _standIns = standIns;
        _versions = new ProfileRouteVersions(db, clock);
    }

    internal static ProfileRoutes? Manifest(ProfileRoutes? routes)
    {
        if (routes is null || routes.State == "removed")
        {
            return routes;
        }
        if (routes.Source == "hello")
        {
            return routes.Metadata();
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(routes, FederationProtocol.Json);
        return bytes.Length > 32768 ? routes.Metadata() : routes;
    }

    internal async Task<PersonalFile?> ApplyAsync(
        PersonalPublisher publisher,
        PersonalProfileEntity profile,
        PersonalFile file,
        CancellationToken ct)
    {
        var local = profile.ServerId == publisher.Server;
        var set = profile.Protocol == AccessProtocol.Awg
            ? Awg(publisher, file, local)
            : Xray(publisher, profile, local);
        var key = $"personal/{profile.Id:D}";
        if (set is null)
        {
            var known = await _db.ProfileRouteVersions.AnyAsync(row => row.Id == key, ct).ConfigureAwait(false);
            if (profile.Protocol == AccessProtocol.Awg)
            {
                return publisher.OnDemand || known ? null : file;
            }
            if (!known)
            {
                return file;
            }
        }

        var routes = await ProfileRoutes.PublishAsync(_versions, key, set, publisher.OnDemand, ct).ConfigureAwait(false);
        var body = file.Body;
        if (profile.Protocol == AccessProtocol.Awg && set is not null && (publisher.OnDemand || set != file.Network))
        {
            var addresses = publisher.OnDemand ? null : set.Addresses;
            body = ClientLink.WithRoutes(body, addresses);
        }

        return file with { Body = body, Routes = routes };
    }

    private RouteSet? Xray(
        PersonalPublisher publisher,
        PersonalProfileEntity profile,
        bool local)
    {
        var profileId = Guid.TryParseExact(profile.BindingId, "D", out var id) ? id : Guid.Empty;
        var resolver = local ? _standIns : null;
        return XrayProfileRoutes.Network(publisher.Template, profileId, resolver);
    }

    private static RouteSet? Awg(PersonalPublisher publisher, PersonalFile file, bool local)
    {
        var network = file.Network;
        if (local || network is null || publisher.Template is not { AllowedIps.Count: > 0 } template)
        {
            return network;
        }

        var ranges = new List<string>(template.AllowedIps);
        ranges.AddRange(network.Pools);
        foreach (var ip in network.Dns)
        {
            if (System.Net.IPAddress.TryParse(ip, out var address))
            {
                var prefix = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
                var route = $"{address}/{prefix}";
                ranges.Add(route);
            }
        }
        return network with { Addresses = ranges };
    }
}
