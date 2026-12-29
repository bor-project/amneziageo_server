using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Answers local Xray queries under the published routing policy.
/// </summary>
internal sealed class XrayDnsAdapter : IDisposable, IAsyncDisposable
{
    private readonly DnsSets _sets;
    private readonly DnsState _state;
    private readonly TimeProvider _time;
    private readonly ILogger<XrayDnsAdapter> _logger;
    private readonly Lock _sync = new();
    private readonly DnsServer _server;
    private string? _endpoint;
    private Session? _active;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayDnsAdapter(
        DnsSets sets,
        DnsState state,
        TimeProvider time,
        ILogger<XrayDnsAdapter> logger)
    {
        _sets = sets;
        _state = state;
        _time = time;
        _logger = logger;
        _server = new DnsServer(AnswerAsync);
    }

    /// <summary>
    /// Reserves a loopback port for both transports.
    /// </summary>
    public string Endpoint
    {
        get
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_endpoint is not null)
                {
                    return _endpoint;
                }

                try
                {
                    var addresses = new[] { IPAddress.Loopback };
                    _server.Start(addresses, 0);
                    var point = new IPEndPoint(IPAddress.Loopback, _server.Port);
                    _endpoint = point.ToString();
                    return _endpoint;
                }
                catch (SocketException ex)
                {
                    _logger.LogWarning(ex, "Failed to bind the Xray DNS listener");
                    throw new XrayFailure("resolver-unavailable");
                }
            }
        }
    }

    /// <summary>
    /// Activates the policy confirmed by the core.
    /// </summary>
    public void Publish(
        string? endpoint,
        RoutePlan? plan,
        IReadOnlySet<string> clientSelectors)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (endpoint is null)
            {
                Stop();
                return;
            }

            if (endpoint != _endpoint || plan is null || !plan.Dns.IsEnabled || plan.Inbound.Count == 0)
            {
                throw new XrayFailure("resolver-unavailable");
            }

            var policy = Project(plan, clientSelectors);
            if (_active is not null && !_active.Plan.Dns.Differs(policy.Dns))
            {
                _active.Plan = policy;
                return;
            }

            var port = _server.Port;
            var settings = policy.Dns;
            var session = new Session(policy, _sets, _state, _time, selected => Allowed(selected, settings, port));
            var previous = Interlocked.Exchange(ref _active, session);
            previous?.Dispose();
        }
    }

    public static bool IsAmbiguous(
        RouteRule rule,
        IReadOnlyList<string> inbounds,
        IReadOnlySet<string> clientSelectors)
    {
        if (!Applies(rule, inbounds, clientSelectors) || rule.Protocol == RouteProtocol.BitTorrent
            || rule.Criteria.Count > 0 && rule.Criteria.All(one => one.DnsMode == TrafficDnsMode.Skip))
        {
            return false;
        }

        return rule.Clients.Count > 0 || rule.Inbounds.Count > 0
            && inbounds.Any(name => !rule.Inbounds.Contains(name, StringComparer.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            Stop();
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private static bool Applies(
        RouteRule rule,
        IReadOnlyList<string> inbounds,
        IReadOnlySet<string> clientSelectors) =>
        rule.IsEnabled && inbounds.Count > 0
        && (rule.Clients.Count == 0 || rule.Clients.Any(clientSelectors.Contains))
        && (rule.Inbounds.Count == 0 || rule.Inbounds.Intersect(inbounds, StringComparer.OrdinalIgnoreCase).Any());

    internal static RoutePlan ProjectProfile(RoutePlan plan, XrayStandInProfile profile)
    {
        var client = XrayRouteBuilder.Selector(profile.Client);
        var inbound = XrayRouteBuilder.Selector(profile.Interface);
        var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { client };
        var source = plan with { Inbound = [inbound] };
        return Project(source, clients, identified: true);
    }

    internal Session ForProfile(
        RoutePlan plan,
        XrayStandInProfile profile,
        DnsStandIns addresses,
        string scope)
    {
        var policy = ProjectProfile(plan, profile);
        var settings = policy.Dns;
        var port = _server.Port;
        return new Session(policy, _sets, _state, _time, selected => Allowed(selected, settings, port),
            addresses, profile.Names, scope);
    }

    private static RoutePlan Project(
        RoutePlan plan,
        IReadOnlySet<string> clientSelectors,
        bool identified = false)
    {
        var legs = new List<RouteLeg>();
        foreach (var leg in plan.Legs)
        {
            var rule = leg.Rule;
            if (!Applies(rule, plan.Inbound, clientSelectors))
            {
                continue;
            }

            var ambiguous = !identified && IsAmbiguous(rule, plan.Inbound, clientSelectors);
            var scoped = rule with
            {
                Clients = [],
                Inbounds = [],
                Action = ambiguous ? RouteAction.Block : rule.Action,
            };
            var projected = leg with { Rule = scoped };
            legs.Add(projected);
        }

        return plan with { Legs = legs, DnsOrigins = [] };
    }

    private async Task<byte[]?> AnswerAsync(
        ReadOnlyMemory<byte> packet,
        bool stream,
        IPAddress? from,
        CancellationToken ct)
    {
        var session = Volatile.Read(ref _active);
        if (session is not null && from is not null && IPAddress.IsLoopback(from))
        {
            var answer = await session.Resolver.AnswerAsync(packet, stream, ct).ConfigureAwait(false);
            var current = Volatile.Read(ref _active);
            if (ReferenceEquals(session, current))
            {
                return answer;
            }
        }

        var request = DnsMessage.Read(packet.Span);
        return request is { IsResponse: false } ? DnsMessage.Refusal(packet.Span, DnsMessage.ServerFailure) : null;
    }

    private void Stop()
    {
        var previous = Interlocked.Exchange(ref _active, null);
        _endpoint = null;
        _server.Stop();
        previous?.Dispose();
    }

    private bool Allowed(DnsResolution selected, DnsSettings settings, int port)
    {
        foreach (var server in selected.Servers)
        {
            if (!DnsRules.Server(server, out var upstream))
            {
                return false;
            }

            var point = upstream.Point;
            var address = Normalize(point.Address);
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                || point.Port == port && address.Equals(IPAddress.Loopback)
                || point.Port == settings.Port && Listens(settings.Listen, address)
                || point.Port == _state.Settings?.Port && Listens(_state.Listening, address))
            {
                return false;
            }
        }

        return true;
    }

    private bool Listens(IReadOnlyList<string> listeners, IPAddress address)
    {
        foreach (var listener in listeners)
        {
            if (IPAddress.TryParse(listener, out var parsed))
            {
                var local = Normalize(parsed);
                if (local.Equals(address))
                {
                    return true;
                }

                if (local.AddressFamily == address.AddressFamily
                    && (local.Equals(IPAddress.Any) || local.Equals(IPAddress.IPv6Any)) && IsLocal(address))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            var addresses = interfaces.SelectMany(one => one.GetIPProperties().UnicastAddresses);
            return addresses.Any(one => one.Address.Equals(address));
        }
        catch (NetworkInformationException ex)
        {
            _logger.LogWarning(ex, "Failed to verify local DNS addresses");
            return true;
        }
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal sealed class Session : IDisposable
    {
        private readonly DnsRoutes _routes;
        private RoutePlan _plan;

        /// <summary>
        /// ctor
        /// </summary>
        public Session(
            RoutePlan plan,
            DnsSets sets,
            DnsState state,
            TimeProvider time,
            Func<DnsResolution, bool> allow,
            DnsStandIns? addresses = null,
            DomainMatcher? names = null,
            string scope = "")
        {
            _plan = plan;
            _routes = new DnsRoutes(() => Plan);
            var settings = plan.Dns;
            var cache = new DnsCache(settings.CacheSize, time);
            Resolver = new DnsResolver(
                _routes,
                cache,
                sets,
                static () => null,
                settings,
                state,
                static _ => Task.CompletedTask,
                routes: _routes,
                allow: allow,
                standIns: addresses,
                standing: _ => names,
                standInScope: scope);
        }

        public RoutePlan Plan
        {
            get => Volatile.Read(ref _plan);
            set => Volatile.Write(ref _plan, value);
        }

        public DnsResolver Resolver { get; }

        public void Dispose() => _routes.Dispose();
    }
}
