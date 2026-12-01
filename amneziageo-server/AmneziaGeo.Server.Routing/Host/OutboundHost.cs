using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Routing.Carrier;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;

namespace AmneziaGeo.Server.Routing.Host;

/// <summary>
/// Puts the outbounds the panel holds on the host and reads back what the host carries.
/// </summary>
public sealed class OutboundHost : IDisposable
{
    private readonly IHostNetwork _network;

    private readonly IAwgDevices _devices;

    private readonly TimeProvider _time;

    private readonly CarrierHost? _carriers;

    private readonly ProbeLive? _probes;

    private readonly ConcurrentDictionary<uint, bool> _ruled = new();
    private readonly ConcurrentDictionary<string, CarrierPath> _paths = new(StringComparer.Ordinal);

    private readonly HostTurn _turn = new();

    private volatile bool _sealed;

    /// <summary>
    /// ctor
    /// </summary>
    public OutboundHost(
        IHostNetwork network,
        IAwgDevices devices,
        TimeProvider? time = null,
        CarrierHost? carriers = null,
        ProbeLive? probes = null)
    {
        _network = network;
        _devices = devices;
        _time = time ?? TimeProvider.System;
        _carriers = carriers;
        _probes = probes;
    }

    /// <summary>
    /// Waits for the change of the outbounds that goes on and holds them until the hold is let go.
    /// </summary>
    public Task<IDisposable> HoldAsync(CancellationToken ct) => _turn.HoldAsync(ct);

    /// <summary>
    /// Lets the gate go.
    /// </summary>
    public void Dispose() => _turn.Dispose();

    /// <summary>
    /// Puts one outbound on the host, or takes it off when it is turned off.
    /// </summary>
    public async Task<OutboundState> ApplyAsync(OutboundConfig outbound, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbound);
        _probes?.Observe(outbound);

        try
        {
            await _network.SealAsync(ct).ConfigureAwait(false);
            _sealed = true;
            if (!outbound.IsEnabled)
            {
                await TakeOffAsync(outbound, ct).ConfigureAwait(false);

                return OutboundState.Missing(outbound.Name);
            }

            if (MissingProxy(outbound))
            {
                await TakeOffAsync(outbound, ct).ConfigureAwait(false);
                _paths[outbound.Name] = PathOf(outbound);
                return OutboundState.Missing(outbound.Name, "outbound-proxy-unavailable");
            }

            if (OutboundKind.HasLink(outbound.Kind))
            {
                await RaiseAsync(outbound, ct).ConfigureAwait(false);
            }

            await LayRuleAsync(outbound, ct).ConfigureAwait(false);

            return State(outbound);
        }
        catch (Exception ex)
            when (ex is HostNetworkException or NetlinkException or SocketException or InvalidOperationException)
        {
            return OutboundState.Missing(outbound.Name, ex.Message);
        }
    }

    /// <summary>
    /// Takes one outbound off the host.
    /// </summary>
    public async Task WithdrawAsync(OutboundConfig outbound, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbound);
        _probes?.Forget(outbound.Name);

        await _network.SealAsync(ct).ConfigureAwait(false);
        _sealed = true;
        await TakeOffAsync(outbound, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Lays again the rule of an outbound the host lost, telling whether it had to.
    /// </summary>
    public async Task<bool> KeepRuleAsync(OutboundConfig outbound, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbound);

        if (!outbound.IsEnabled || !_ruled.ContainsKey(outbound.Mark))
        {
            return false;
        }

        return await _network
            .RuleAsync(outbound.Mark, outbound.Table, OutboundRules.PriorityOf(outbound.Mark), true, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Lays again the rule that refuses a marked packet no outbound takes when the host lost it, telling whether it
    /// had to.
    /// </summary>
    public async Task<bool> KeepSealAsync(CancellationToken ct) =>
        _sealed && await _network.SealAsync(ct).ConfigureAwait(false);

    /// <summary>
    /// Tells whether the outbound's policy rule was installed.
    /// </summary>
    public bool HasRule(uint mark) => _ruled.ContainsKey(mark);

    /// <summary>
    /// Brings up the interface of an outbound the host holds down or lost, telling whether it had to.
    /// </summary>
    public async Task<bool> MendAsync(OutboundConfig outbound, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbound);

        if (!outbound.IsEnabled || !OutboundKind.HasLink(outbound.Kind))
        {
            return false;
        }

        if (await FollowPathAsync(outbound, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (MissingProxy(outbound))
        {
            return false;
        }

        // Lays a gone interface again with its keys and its carrier.
        if (!_network.HasLink(outbound.Name) || (outbound.UsageProxy is not null && !_ruled.ContainsKey(outbound.Mark)))
        {
            await RaiseAsync(outbound, ct).ConfigureAwait(false);
            if (outbound.UsageProxy is not null && !_ruled.ContainsKey(outbound.Mark))
            {
                await LayRuleAsync(outbound, ct).ConfigureAwait(false);
            }

            return true;
        }

        if (!IsDown(outbound))
        {
            return false;
        }

        var mtu = await _network.UpAsync(outbound.Name, OutboundDevice.Hosts(outbound.Address), outbound.Mtu, ct)
            .ConfigureAwait(false);
        await _network.RouteAsync(outbound.Name, outbound.Table, mtu, ct).ConfigureAwait(false);

        return true;
    }

    public async Task<bool> FollowPathAsync(OutboundConfig outbound, CancellationToken ct)
    {
        if (!outbound.IsEnabled || !PathChanged(outbound))
        {
            return false;
        }

        await WithdrawAsync(outbound, ct).ConfigureAwait(false);
        await ApplyAsync(outbound, ct).ConfigureAwait(false);
        return true;
    }

    private async Task LayRuleAsync(OutboundConfig outbound, CancellationToken ct)
    {
        await _network.RuleAsync(outbound.Mark, outbound.Table, OutboundRules.PriorityOf(outbound.Mark), true, ct)
            .ConfigureAwait(false);
        _ruled[outbound.Mark] = true;
    }

    private async Task TakeOffAsync(OutboundConfig outbound, CancellationToken ct)
    {
        await _network
            .RuleAsync(outbound.Mark, outbound.Table, OutboundRules.PriorityOf(outbound.Mark), false, ct)
            .ConfigureAwait(false);
        _ruled.TryRemove(outbound.Mark, out _);

        if (!OutboundKind.HasLink(outbound.Kind))
        {
            return;
        }

        _carriers?.Withdraw(outbound.Name);
        await _network.ClearRouteAsync(outbound.Table, ct).ConfigureAwait(false);
        if (_network.HasLink(outbound.Name))
        {
            await _network.RemoveLinkAsync(outbound.Name, ct).ConfigureAwait(false);
        }

        _paths.TryRemove(outbound.Name, out _);
    }

    /// <summary>
    /// Puts every outbound the panel holds on the host and returns what the host carries.
    /// </summary>
    public async Task<IReadOnlyList<OutboundState>> SyncAsync(
        IReadOnlyList<OutboundConfig> outbounds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbounds);

        var states = new List<OutboundState>(outbounds.Count);
        foreach (var outbound in outbounds)
        {
            states.Add(await ApplyAsync(outbound, ct).ConfigureAwait(false));
        }

        await FirewallAsync(outbounds, ct).ConfigureAwait(false);

        return states;
    }

    /// <summary>
    /// Puts the rules that let traffic out through the outbounds on the host.
    /// </summary>
    public async Task FirewallAsync(IReadOnlyList<OutboundConfig> outbounds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbounds);

        var uplink = await _network.UplinkAsync(ct).ConfigureAwait(false);
        await _network.FirewallAsync(OutboundRuleset.Text(outbounds, uplink), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns what the host holds for one outbound.
    /// </summary>
    public OutboundState State(OutboundConfig outbound)
    {
        ArgumentNullException.ThrowIfNull(outbound);

        if (outbound.IsEnabled && MissingProxy(outbound))
        {
            return OutboundState.Missing(outbound.Name, "outbound-proxy-unavailable");
        }

        if (outbound.IsEnabled && PathChanged(outbound))
        {
            return OutboundState.Missing(outbound.Name, "outbound-path-pending");
        }

        var now = _time.GetUtcNow();
        var reading = _probes?.Find(outbound, now);
        if (!OutboundKind.HasLink(outbound.Kind))
        {
            return new OutboundState(outbound.Name, true, string.Empty, null, 0, 0, true, string.Empty, reading)
            {
                Counted = false,
            };
        }

        try
        {
            var state = OutboundDevice.State(outbound, _devices.Find(outbound.Name), now) with
            {
                Probe = reading,
            };

            if (outbound.IsEnabled && !_network.HasLink(outbound.Name))
            {
                return state with { IsAlive = false, Fault = $"the interface '{outbound.Name}' is gone" };
            }

            return IsDown(outbound)
                ? state with { IsAlive = false, Fault = $"the interface '{outbound.Name}' is down" }
                : state;
        }
        catch (Exception ex) when (ex is NetlinkException or IOException or InvalidOperationException)
        {
            return OutboundState.Missing(outbound.Name, ex.Message);
        }
    }

    /// <summary>
    /// Returns what the host holds for every outbound.
    /// </summary>
    public IReadOnlyList<OutboundState> States(IReadOnlyList<OutboundConfig> outbounds)
    {
        ArgumentNullException.ThrowIfNull(outbounds);

        return [.. outbounds.Select(State)];
    }

    /// <summary>
    /// Names the outbounds the host carries traffic through right now.
    /// </summary>
    public IReadOnlyList<string> Carrying(IReadOnlyList<OutboundConfig> outbounds)
    {
        ArgumentNullException.ThrowIfNull(outbounds);

        return [.. States(outbounds).Where(state => state.Carries).Select(state => state.Name)];
    }

    private async Task RaiseAsync(OutboundConfig outbound, CancellationToken ct)
    {
        var server = await ServerAsync(outbound, ct).ConfigureAwait(false);
        var update = OutboundDevice.Update(outbound, server);
        if (Differs(outbound.Name, update.Obfuscation))
        {
            await _network.RemoveLinkAsync(outbound.Name, ct).ConfigureAwait(false);
        }

        if (!_network.HasLink(outbound.Name))
        {
            await _network.AddLinkAsync(outbound.Name, ct).ConfigureAwait(false);
        }

        _devices.Apply(update with { ReplacePeers = !Holds(outbound) });
        var mtu = await _network.UpAsync(outbound.Name, OutboundDevice.Hosts(outbound.Address), outbound.Mtu, ct)
            .ConfigureAwait(false);
        await _network.RouteAsync(outbound.Name, outbound.Table, mtu, ct).ConfigureAwait(false);
        _paths[outbound.Name] = PathOf(outbound);
    }

    private static bool MissingProxy(OutboundConfig outbound) =>
        outbound.UsesProxy && (outbound.ActiveProxy is not null || outbound.ProxyId is not null) && outbound.CarrierLink is null;

    private bool PathChanged(OutboundConfig outbound) =>
        _paths.TryGetValue(outbound.Name, out var path) && path != PathOf(outbound);

    private static CarrierPath PathOf(OutboundConfig outbound) => outbound.UsesProxy
        ? new CarrierPath(true, outbound.ActiveProxy, outbound.CarrierLink, outbound.CarrierToken, outbound.Proxy)
        : new CarrierPath(false, null, null, string.Empty, string.Empty);

    private sealed record CarrierPath(bool UsesProxy, string? Choice, OutboundProxyLink? Link, string Token, string Legacy);

    private bool IsDown(OutboundConfig outbound) =>
        OutboundKind.HasLink(outbound.Kind) && _network.HasLink(outbound.Name) && !_network.IsUp(outbound.Name);

    private bool Holds(OutboundConfig outbound) =>
        _devices.Find(outbound.Name)?.Peers.All(peer => peer.PublicKey == outbound.PeerKey) == true;

    // Tells whether the interface carries another obfuscation.
    private bool Differs(string name, AwgObfuscation? wanted) =>
        _network.HasLink(name) && _devices.Find(name) is { } device && !device.Obfuscation.SameAs(wanted);

    private async Task<IPEndPoint> ServerAsync(OutboundConfig outbound, CancellationToken ct)
    {
        if (!outbound.UsesProxy)
        {
            _carriers?.Withdraw(outbound.Name);
            var address = await HostAddress.ResolveAsync(outbound.Host, ct).ConfigureAwait(false);

            return new IPEndPoint(address, outbound.Port);
        }

        var carriers = _carriers
            ?? throw new HostNetworkException($"'{outbound.Name}' asks for a websocket the panel does not carry");
        var port = await carriers.RaiseAsync(outbound, ct).ConfigureAwait(false);

        return new IPEndPoint(IPAddress.Loopback, port);
    }
}
