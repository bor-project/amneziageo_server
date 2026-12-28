using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Geo.Files;
using AmneziaGeo.Server.Routing.Access;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Names;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Rules;

/// <summary>
/// Coordinates publication of routing plans.
/// </summary>
public sealed class RoutePlans : IDisposable
{
    private readonly HostTurn _turn = new();
    private RoutePlan? _held;
    private volatile bool _retry;

    internal bool Retry => _retry;

    internal Task<IDisposable> HoldAsync(CancellationToken ct) => _turn.HoldAsync(ct);

    internal void Rejected(RoutePlan plan)
    {
        _retry = plan.Ways.Balancers.Any(group => group.IsEnabled)
            || Held?.Ways.Balancers.Any(group => group.IsEnabled) == true;
    }

    public void Dispose() => _turn.Dispose();

    /// <summary>
    /// Returns the active routing plan.
    /// </summary>
    public RoutePlan? Held => Volatile.Read(ref _held);

    /// <summary>
    /// Raised when a plan is kept.
    /// </summary>
    public event Action? Kept;

    /// <summary>
    /// Publishes the active plan.
    /// </summary>
    public void Keep(RoutePlan plan)
    {
        Volatile.Write(ref _held, plan);
        _retry = false;
        Kept?.Invoke();
    }
}

/// <summary>
/// Builds the routing plan out of what the panel holds and puts it on the host.
/// </summary>
public sealed class RouteApplier
{
    private readonly RouteStore _rules;

    private readonly OutboundStore _outbounds;

    private readonly BalanceStore _balancers;

    private readonly ConfigStore _configs;

    private readonly GeoStore _geo;

    private readonly DnsStore _dns;

    private readonly DnsState _resolver;

    private readonly IGeoFileStore _files;

    private readonly RoutePlans _plans;

    private readonly BalanceLive _live;

    private readonly DnsSets _sets;

    private readonly ClientStore _clients;

    private readonly OutboundHost _host;

    private readonly AccessGate _gate;

    private readonly NameGate _names;

    private readonly TemplateStore _templates;

    private readonly StandInBook _book;

    private readonly IHostNetwork _network;

    private readonly ILogger<RouteApplier> _logger;

    private readonly ClientRoutingUpdates? _routing;

    /// <summary>
    /// ctor
    /// </summary>
    public RouteApplier(
        RouteStore rules,
        OutboundStore outbounds,
        BalanceStore balancers,
        ConfigStore configs,
        GeoStore geo,
        DnsStore dns,
        DnsState resolver,
        IGeoFileStore files,
        RoutePlans plans,
        BalanceLive live,
        DnsSets sets,
        ClientStore clients,
        OutboundHost host,
        AccessGate gate,
        NameGate names,
        TemplateStore templates,
        StandInBook book,
        IHostNetwork network,
        ILogger<RouteApplier> logger,
        ClientRoutingUpdates? routing = null)
    {
        _network = network;
        _logger = logger;
        _routing = routing;
        _names = names;
        _templates = templates;
        _book = book;
        _rules = rules;
        _outbounds = outbounds;
        _balancers = balancers;
        _configs = configs;
        _geo = geo;
        _dns = dns;
        _resolver = resolver;
        _files = files;
        _plans = plans;
        _live = live;
        _sets = sets;
        _clients = clients;
        _host = host;
        _gate = gate;
    }

    /// <summary>
    /// Expands the rules the panel holds over the geo databases and the outbounds.
    /// </summary>
    public Task<RoutePlan> BuildAsync(CancellationToken ct) => BuildAsync(null, null, false, ct);

    internal Task<RoutePlan> BuildForXrayAsync(
        IReadOnlyList<string> inbounds,
        IReadOnlySet<string> clients,
        bool sharedNetwork,
        CancellationToken ct) => BuildAsync(inbounds, clients, sharedNetwork, ct);

    private async Task<RoutePlan> BuildAsync(
        IReadOnlyList<string>? routeInbounds,
        IReadOnlySet<string>? routeClients,
        bool sharedNetwork,
        CancellationToken ct)
    {
        var rules = await _rules.TableAsync(ct).ConfigureAwait(false);
        var outbounds = await _outbounds.ListAsync(ct).ConfigureAwait(false);
        var balancers = await _balancers.ListAsync(ct).ConfigureAwait(false);
        var configs = await _configs.ListAsync(ct).ConfigureAwait(false);
        var sources = await _geo.ListAsync(ct).ConfigureAwait(false);
        var resolver = routeInbounds is null
            ? _resolver.Settings ?? (await _dns.ReadAsync(ct).ConfigureAwait(false)) with { IsEnabled = false }
            : _resolver.Chosen ?? await _dns.ReadAsync(ct).ConfigureAwait(false);
        var clients = await _clients.ListAsync(ct).ConfigureAwait(false);
        var basic = await _rules.ReadBasicAsync(ct).ConfigureAwait(false);
        var standIns = await StandInsAsync(resolver, ct).ConfigureAwait(false);
        var states = _host.States(outbounds, balancers);
        var latencies = Latencies(states);
        var interfaces = routeInbounds ?? [.. configs.Select(config => config.Name)];
        var index = GeoIndex.Load(sources, _files);
        var paths = Paths(_host, outbounds, states);
        var alive = routeInbounds is null
            ? states.Where(one => one.Carries).Select(one => one.Name).ToHashSet(StringComparer.Ordinal)
            : _live.Alive;
        if (sharedNetwork)
        {
            var usable = outbounds.Where(one => one.Mark == 0 || _host.HasRule(one.Mark))
                .Select(one => one.Name).ToHashSet(StringComparer.Ordinal);
            alive = states.Where(one => one.Carries && usable.Contains(one.Name))
                .Select(one => one.Name).ToHashSet(StringComparer.Ordinal);
        }
        return RoutePlan.Build(
            rules,
            outbounds,
            index,
            interfaces,
            resolver,
            balancers,
            alive,
            clients,
            basic,
            latencies,
            paths,
            routeClients) with
        {
            HostDns = SystemDns.Servers(configs.SelectMany(config => config.Address).Concat(resolver.Listen), resolver.Port, _logger),
            DnsOrigins = clients.Where(client => client.IsEnabled)
                .Join(configs, client => client.ConfigId, config => config.Id, (client, config) => (Client: client, config.Name))
                .SelectMany(one => one.Client.Address.Select(address => Origin(address, one.Name)))
                .OfType<DnsOrigin>().ToArray(),
            Journal = _gate.Group,
            Reading = _names.Offer,
            StandIns = standIns,
            Unanswered = _resolver.KeptOut,
        };
    }

    internal static IReadOnlyDictionary<string, double> Latencies(IReadOnlyList<OutboundState> states) =>
        states.Where(one => one.Probe?.LatencyMilliseconds is not null)
            .ToDictionary(one => one.Name, one => one.Probe!.LatencyMilliseconds!.Value, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, OutboundState> Paths(OutboundHost host,
        IReadOnlyList<OutboundConfig> outbounds, IReadOnlyList<OutboundState> states)
    {
        var installed = outbounds.Where(one => one.IsEnabled && host.HasRule(one.Mark))
            .Select(one => one.Name).ToHashSet(StringComparer.Ordinal);
        return states.Where(one => one.HasLink && one.Fault.Length == 0 && installed.Contains(one.Name))
            .ToDictionary(one => one.Name, StringComparer.Ordinal);
    }

    private static DnsOrigin? Origin(string text, string inbound) =>
        AwgAllowedIp.TryParse(text, out var range)
            ? new DnsOrigin(new System.Net.IPNetwork(range.Network().Address, range.Cidr), inbound)
            : null;

    /// <summary>
    /// Returns the active plan or initializes the resolver at startup.
    /// </summary>
    public async Task<RoutePlan> ReadAsync(CancellationToken ct)
    {
        if (_plans.Held is { } held)
        {
            return held;
        }

        using var hold = await _plans.HoldAsync(ct).ConfigureAwait(false);
        if (_plans.Held is { } current)
        {
            return current;
        }

        var initial = await BuildAsync(ct).ConfigureAwait(false);
        if (!_plans.Retry)
        {
            _plans.Keep(initial);
        }
        return initial;
    }

    /// <summary>
    /// Puts the rules on the host.
    /// </summary>
    public Task<RoutePlan> ApplyAsync(CancellationToken ct) => ApplyAsync(false, ct);

    /// <summary>
    /// Refreshes the rules and DNS origins for the clients.
    /// </summary>
    public async Task FollowClientsAsync(CancellationToken ct, bool rulesChanged = false)
    {
        await _book.RefreshAsync(_templates, _geo, _files, _clients, ct).ConfigureAwait(false);
        _book.NotifyRefreshed();
        if (rulesChanged || (await ReadAsync(ct).ConfigureAwait(false)).Legs.Any(leg => leg.Rule.Clients.Count > 0
            || leg.IsOnHost && leg.Rule.Inbounds.Count > 0 && leg.Rule.Protocol != RouteProtocol.BitTorrent))
        {
            await SettleAsync(ct).ConfigureAwait(false);
        }

        _routing?.Refresh();
    }

    /// <summary>
    /// Has the resolver take the templates anew and puts the rules on the host anew when the templates turned the
    /// stand-in addresses on or off.
    /// </summary>
    public async Task FollowStandInsAsync(CancellationToken ct)
    {
        await _book.RefreshAsync(_templates, _geo, _files, _clients, ct).ConfigureAwait(false);
        _book.NotifyRefreshed();
        var plan = await ReadAsync(ct).ConfigureAwait(false);
        if (plan.StandIns != await StandInsAsync(plan.Dns, ct).ConfigureAwait(false))
        {
            await SettleAsync(ct).ConfigureAwait(false);
        }

        _routing?.Refresh();
    }

    /// <summary>
    /// Tries to apply the routing rules to the host.
    /// </summary>
    public Task<RoutePlan> SettleAsync(CancellationToken ct) => ApplyAsync(true, ct);

    private async Task<RoutePlan> ApplyAsync(bool defer, CancellationToken ct)
    {
        using var hold = await _plans.HoldAsync(ct).ConfigureAwait(false);
        var plan = await BuildAsync(ct).ConfigureAwait(false);
        try
        {
            return await LayAsync(plan, ct).ConfigureAwait(false);
        }
        catch (HostNetworkException ex)
        {
            if (!_plans.Retry)
            {
                _logger.LogWarning(ex, "The host refused the routing rules");
            }
            _plans.Rejected(plan);
            if (!defer)
            {
                throw;
            }

            return plan;
        }
    }

    public async Task<RoutePlan> SettlePathsAsync(CancellationToken ct)
    {
        using var hold = await _host.HoldAsync(ct).ConfigureAwait(false);
        var outbounds = await _outbounds.ListAsync(ct).ConfigureAwait(false);
        foreach (var outbound in outbounds)
        {
            await _host.FollowPathAsync(outbound, ct).ConfigureAwait(false);
        }

        return await SettleAsync(ct).ConfigureAwait(false);
    }

    // Tells whether the resolver answers some clients with stand-in addresses.
    private async Task<bool> StandInsAsync(DnsSettings resolver, CancellationToken ct) =>
        resolver.IsEnabled
        && (await _templates.EffectiveListAsync(ct).ConfigureAwait(false)).Any(template => template.RoutesByName());

    private async Task<RoutePlan> LayAsync(RoutePlan plan, CancellationToken ct)
    {
        var laid = await RulesAsync(plan, ct).ConfigureAwait(false);
        if (laid.Ways.Alive is { } alive)
        {
            _live.Keep(alive);
        }
        _plans.Keep(laid);
        await GuardAsync(laid, ct).ConfigureAwait(false);
        _routing?.Applied(laid);

        return laid;
    }

    // Puts the guards of the resolver on the host, leaving the rules as they were laid when the host refuses them.
    private async Task GuardAsync(RoutePlan plan, CancellationToken ct)
    {
        try
        {
            await _network.FirewallAsync(RouteRuleset.Guarding(plan), ct).ConfigureAwait(false);
        }
        catch (HostNetworkException ex)
        {
            _logger.LogWarning(ex, "the host did not take the guards of the resolver");
        }
    }

    private async Task<RoutePlan> RulesAsync(RoutePlan plan, CancellationToken ct)
    {
        try
        {
            await _sets.LayAsync(RouteRuleset.Text(plan), plan, ct).ConfigureAwait(false);

            return plan;
        }
        catch (HostNetworkException) when (plan.Reading is { Port: not null, Queue: not null })
        {
            _names.ClosePort();
            var queued = plan with { Reading = plan.Reading with { Port = null } };
            return await RulesAsync(queued, ct).ConfigureAwait(false);
        }
        catch (HostNetworkException ex) when (plan.Reading is not null)
        {
            var plain = plan with { Reading = null };
            var laid = await RulesAsync(plain, ct).ConfigureAwait(false);
            _names.CloseQueue($"the host did not take the rules that show connections to the panel: {ex.Message}");
            _names.ClosePort();

            return laid;
        }
        catch (HostNetworkException ex) when (plan.Journal is not null)
        {
            var bare = plan with { Journal = null };
            await _sets.LayAsync(RouteRuleset.Text(bare), bare, ct).ConfigureAwait(false);
            _gate.Close($"the host did not take the rules that log the connections: {ex.Message}");

            return bare;
        }
    }
}
