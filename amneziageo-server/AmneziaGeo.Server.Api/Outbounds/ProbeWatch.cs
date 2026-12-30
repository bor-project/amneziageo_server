using System.Net.Sockets;

using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Outbounds;

/// <summary>
/// Probes the outbounds that are due one and lays the rules again when a verdict changes; the same round lays again
/// the interfaces and the rules of the outbounds and the interfaces of the endpoints the host lost, looking at the host
/// when the kernel told of a change.
/// </summary>
public sealed class ProbeWatch : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;

    private readonly ProbeRunner _runner;

    private readonly ProbeLive _live;

    private readonly OutboundHost _host;

    private readonly ConfigWatch _endpoints;

    private readonly DatabaseVersion _version;

    private readonly HostChanges _changes;

    private readonly TimeProvider _time;

    private readonly ILogger<ProbeWatch> _logger;

    private readonly Dictionary<string, DateTimeOffset> _resting = new(StringComparer.Ordinal);

    private IReadOnlyList<OutboundConfig> _outbounds = [];

    private long? _seen;

    private DateTimeOffset? _rulesAgain;

    /// <summary>
    /// ctor
    /// </summary>
    public ProbeWatch(
        IServiceScopeFactory scopes,
        ProbeRunner runner,
        ProbeLive live,
        OutboundHost host,
        ConfigWatch endpoints,
        DatabaseVersion version,
        HostChanges changes,
        TimeProvider time,
        ILogger<ProbeWatch> logger)
    {
        _scopes = scopes;
        _runner = runner;
        _live = live;
        _host = host;
        _endpoints = endpoints;
        _version = version;
        _changes = changes;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Probes every outbound that is due one.
    /// </summary>
    public async Task LookAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var services = scope.ServiceProvider;
            var changed = _changes.Take();
            await _endpoints.LookAsync(services, changed, ct).ConfigureAwait(false);
            var (outbounds, moved) = await KeepAsync(services, changed, ct).ConfigureAwait(false);
            var due = outbounds.Where(one => _runner.IsDue(one)
                && (one.Kind != OutboundKind.Xray || _host.State(one).HasLink)).ToArray();
            foreach (var outbound in due)
            {
                moved |= await _runner.RunAsync(outbound, ct).ConfigureAwait(false);
            }

            if (!moved && !SelectionChanged(services, outbounds, changed || due.Length > 0))
            {
                return;
            }

            await services.GetRequiredService<RouteApplier>().SettleAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            _logger.LogWarning(ex, "the outbounds were not probed");
        }
    }

    private bool SelectionChanged(IServiceProvider services, IReadOnlyList<OutboundConfig> outbounds, bool rechecked)
    {
        var plans = services.GetRequiredService<RoutePlans>();
        if (plans.Retry)
        {
            return true;
        }

        var plan = plans.Held;
        if (plan is null)
        {
            return false;
        }

        var watched = plan.Ways.Balancers.Where(one => one.IsEnabled &&
            (one.Strategy is BalanceStrategy.Best or BalanceStrategy.LeastLoad
                || rechecked && !one.Members.Any(name => plan.Ways.IsAlive(name) && plan.Ways.Outbound(name) is { IsEnabled: true }))).ToArray();
        var linked = rechecked
            ? plan.Legs.Where(leg => leg.IsOnHost && leg.Rule.Action == RouteAction.Out)
                .Select(leg => leg.Rule.Outbound.Trim()).Distinct(StringComparer.Ordinal)
                .Select(plan.Ways.Outbound).OfType<OutboundConfig>()
                .Where(one => one.IsEnabled && OutboundKind.HasLink(one.Kind)).ToArray()
            : [];
        if (watched.Length == 0 && linked.Length == 0)
        {
            return false;
        }

        var states = _host.States(outbounds, plan.Ways.Balancers);
        var next = plan.Ways with
        {
            Latencies = RouteApplier.Latencies(states),
            Alive = states.Where(one => one.Carries).Select(one => one.Name).ToHashSet(StringComparer.Ordinal),
            Paths = RouteApplier.Paths(_host, outbounds, states),
        };
        return linked.Any(one => plan.Ways.CanUse(one) != next.CanUse(one))
            || watched.Any(one => !Selected(plan.Ways, one).SequenceEqual(Selected(next, one), StringComparer.Ordinal));
    }

    private static IEnumerable<string> Selected(RouteWays ways, Balancer balancer)
    {
        var (_, candidates) = ways.Members(balancer);
        if (balancer.Strategy == BalanceStrategy.LeastLoad && candidates.Length > 0)
        {
            var selected = ways.Preferred(balancer, candidates);
            return [selected.Name, ways.HasLoad(candidates) ? "measured" : "fallback"];
        }

        return candidates.Length > 0 && !BalanceStrategy.Spreads(balancer.Strategy)
            ? [ways.Preferred(balancer, candidates).Name]
            : candidates.Select(one => one.Name);
    }

    // Reads the outbounds when the database changed and, when the host or the outbounds changed or something the host
    // refused is due to be tried again, lays again what the host lost of them while a change of the outbounds waits.
    private async Task<(IReadOnlyList<OutboundConfig> Outbounds, bool Moved)> KeepAsync(
        IServiceProvider services,
        bool changed,
        CancellationToken ct)
    {
        using var hold = await _host.HoldAsync(ct).ConfigureAwait(false);
        var version = _version.Read();
        var fresh = version is null || version != _seen;
        if (fresh)
        {
            _outbounds = await services.GetRequiredService<OutboundStore>().ListAsync(ct).ConfigureAwait(false);
            _seen = version;
        }

        var outbounds = _outbounds;
        var reset = _live.Sync(outbounds);
        var now = _time.GetUtcNow();
        var moved = reset;
        if (changed || fresh || _resting.Values.Any(again => again <= now) || _rulesAgain <= now)
        {
            if (fresh)
            {
                Forget(outbounds);
            }

            moved |= await MendAsync(outbounds, fresh, now, ct).ConfigureAwait(false);
            if (fresh || !(_rulesAgain > now))
            {
                await KeepRulesAsync(outbounds, now, ct).ConfigureAwait(false);
            }
        }

        foreach (var outbound in outbounds)
        {
            try
            {
                moved |= await _host.TryAlternateAddressAsync(outbound, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HostNetworkException or NetlinkException or SocketException)
            {
                _logger.LogWarning(ex, "the alternate address of '{Outbound}' could not be installed", outbound.Name);
            }
        }

        return (outbounds, moved);
    }

    // Lets go of the waits of the outbounds that are gone.
    private void Forget(IReadOnlyList<OutboundConfig> outbounds)
    {
        foreach (var gone in _resting.Keys.Where(name => outbounds.All(one => one.Name != name)).ToArray())
        {
            _resting.Remove(gone);
        }
    }

    // Lays again the interfaces the host lost, an interface it refused within the wait only when the outbounds changed.
    private async Task<bool> MendAsync(IReadOnlyList<OutboundConfig> outbounds, bool fresh, DateTimeOffset now, CancellationToken ct)
    {
        var mended = false;
        foreach (var outbound in outbounds)
        {
            if (!fresh && _resting.TryGetValue(outbound.Name, out var again) && again > now)
            {
                continue;
            }

            try
            {
                var gone = !_host.State(outbound).HasLink;
                var laid = await _host.MendAsync(outbound, ct).ConfigureAwait(false);
                if (gone && !laid && outbound is { Kind: OutboundKind.Xray, IsEnabled: true, XrayAllowed: true })
                {
                    var retry = _resting.ContainsKey(outbound.Name) ? ConfigWatch.Retry : ProbeDefaults.Tick;
                    _resting[outbound.Name] = now + retry;
                    continue;
                }

                _resting.Remove(outbound.Name);
                if (!laid)
                {
                    continue;
                }

                mended = true;
                if (gone)
                {
                    _logger.LogWarning("the interface of '{Outbound}' was gone and is laid again", outbound.Name);
                }
                else
                {
                    _logger.LogWarning("the interface of '{Outbound}' was down and is up again", outbound.Name);
                }
            }
            catch (Exception ex) when (ex is HostNetworkException or NetlinkException or SocketException)
            {
                _resting[outbound.Name] = now + ConfigWatch.Retry;
                _logger.LogWarning(ex, "the interface of '{Outbound}' did not come up", outbound.Name);
            }
        }

        return mended;
    }

    // Lays again the rules of the outbounds the host lost.
    private async Task KeepRulesAsync(IReadOnlyList<OutboundConfig> outbounds, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            if (await _host.KeepSealAsync(ct).ConfigureAwait(false))
            {
                _logger.LogWarning("the rule that refuses marked packets no outbound takes was gone and is laid again");
            }

            foreach (var outbound in outbounds)
            {
                if (await _host.KeepRuleAsync(outbound, ct).ConfigureAwait(false))
                {
                    _logger.LogWarning("the rule of '{Outbound}' was gone and is laid again", outbound.Name);
                }
            }

            _rulesAgain = null;
        }
        catch (Exception ex) when (ex is HostNetworkException or NetlinkException or SocketException)
        {
            _rulesAgain = now + ConfigWatch.Retry;
            _logger.LogWarning(ex, "the rules of the outbounds were not laid again");
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await LookAsync(stopping).ConfigureAwait(false);
                await _changes.WaitAsync(ProbeDefaults.Tick, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
