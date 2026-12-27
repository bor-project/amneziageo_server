using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Rules;

/// <summary>
/// Tells where the rules the host carries send the traffic asked about.
/// </summary>
public sealed class RouteTester
{
    private readonly RouteApplier _applier;

    private readonly ClientStore _clients;

    private readonly ConfigStore _configs;

    private readonly DnsSets _sets;

    private readonly DnsHost _dns;

    /// <summary>
    /// ctor
    /// </summary>
    public RouteTester(
        RouteApplier applier,
        ClientStore clients,
        ConfigStore configs,
        DnsSets sets,
        DnsHost dns)
    {
        _applier = applier;
        _clients = clients;
        _configs = configs;
        _sets = sets;
        _dns = dns;
    }

    /// <summary>
    /// Returns where the rules send the traffic, or why the question is unusable.
    /// </summary>
    public async Task<(RouteFault? Fault, RouteTestResponse? Answer)> TestAsync(
        RouteTestRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var target = Host(request.Target);
        var name = IPAddress.TryParse(target, out var bare) ? string.Empty : target;
        if (name.Length > 0 && RouteRules.Target(name) is not { Kind: GeoRuleKind.Domain })
        {
            return (new RouteFault("bad-test-target", $"'{target}' is not a name or an address"), null);
        }

        var protocol = (request.Protocol ?? RouteProtocol.Tcp).Trim().ToLowerInvariant();
        if (protocol is not (RouteProtocol.Tcp or RouteProtocol.Udp))
        {
            return (new RouteFault("bad-protocol", $"'{protocol}' is not a protocol the traffic carries"), null);
        }

        if (Port(request.Port) is null || Port(request.SourcePort) is null)
        {
            return (new RouteFault("bad-port", "a port runs from 1 to 65535"), null);
        }

        var (fault, sources, inbound) = await FromAsync(request.Client, ct).ConfigureAwait(false);
        if (fault is not null)
        {
            return (fault, null);
        }

        var source = sources.FirstOrDefault();
        var (addresses, resolver) = bare is null
            ? await AskAsync(name, source, inbound, ct).ConfigureAwait(false)
            : (new[] { bare }, string.Empty);
        var plan = await _applier.ReadAsync(ct).ConfigureAwait(false);
        var query = new RouteQuery
        {
            Name = name.ToLowerInvariant(),
            Addresses = addresses,
            Port = request.Port ?? 0,
            SourcePort = request.SourcePort ?? 0,
            Protocol = protocol,
            Sources = sources,
            Inbound = inbound,
        };

        var verdict = RouteProbe.Test(plan, query, _sets.Holds);
        var answer = RouteTestDetails.Describe(plan, query, verdict, inbound, resolver);
        return (null, answer);
    }

    internal static string Host(string? text)
    {
        var body = (text ?? string.Empty).Trim();

        return body.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(body, UriKind.Absolute, out var uri)
            ? uri.IdnHost.Trim('[', ']')
            : body.TrimEnd('.');
    }

    internal static int? Port(int? port) => port is null or (>= 1 and <= 65535) ? port ?? 0 : null;

    private async Task<(RouteFault? Fault, IReadOnlyList<IPAddress> Sources, string Inbound)> FromAsync(
        string? client,
        CancellationToken ct)
    {
        var body = (client ?? string.Empty).Trim();
        if (body.Length == 0)
        {
            return (null, [], string.Empty);
        }

        var configs = await _configs.ListAsync(ct).ConfigureAwait(false);
        if (IPAddress.TryParse(body, out var address))
        {
            var holder = configs.FirstOrDefault(config => RouteProbe.Within(config.Address, address));

            return (null, [address], holder?.Name ?? string.Empty);
        }

        var clients = await _clients.ListAsync(ct).ConfigureAwait(false);
        var found = clients.FirstOrDefault(one => string.Equals(one.Name, body, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            return (new RouteFault("unknown-client", $"there is no client called '{body}'"), [], string.Empty);
        }

        var sources = found.Address
            .Select(text => AwgAllowedIp.TryParse(text, out var range) ? range.Address : null)
            .OfType<IPAddress>()
            .ToArray();

        return (null, sources, configs.FirstOrDefault(config => config.Id == found.ConfigId)?.Name ?? string.Empty);
    }

    private async Task<(IPAddress[] Addresses, string Resolver)> AskAsync(
        string name,
        IPAddress? client,
        string inbound,
        CancellationToken ct)
    {
        var answered = await _dns.AskAsync(name, ct, client, inbound).ConfigureAwait(false);
        if (answered is not null)
        {
            return ([.. answered.Distinct()], "panel");
        }

        try
        {
            var resolved = await System.Net.Dns.GetHostAddressesAsync(name, ct).ConfigureAwait(false);
            return ([.. resolved.Distinct()], "system");
        }
        catch (SocketException)
        {
            return ([], "system");
        }
    }
}
