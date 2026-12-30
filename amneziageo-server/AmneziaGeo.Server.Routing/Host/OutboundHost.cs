using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Carrier;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;

namespace AmneziaGeo.Server.Routing.Host;

/// <summary>
/// Puts the outbounds the panel holds on the host and reads back what the host carries.
/// </summary>
public sealed class OutboundHost : IDisposable
{
    private static readonly TimeSpan AddressWait = TimeSpan.FromSeconds(15);

    private readonly IHostNetwork _network;
    private readonly ConnectionLoad? _load;

    private readonly IAwgDevices _devices;

    private readonly TimeProvider _time;

    private readonly CarrierHost? _carriers;

    private readonly ProbeLive? _probes;
    private readonly IXrayOutbound? _xray;

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPEndPoint, bool> _hasRoute;
    private readonly ConcurrentDictionary<string, EndpointAttempt> _attempts = new(StringComparer.Ordinal);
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
        ProbeLive? probes = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPEndPoint, bool>? hasRoute = null,
        IXrayOutbound? xray = null,
        ConnectionLoad? load = null)
    {
        _network = network;
        _devices = devices;
        _time = time ?? TimeProvider.System;
        _carriers = carriers;
        _probes = probes;
        _xray = xray;
        _load = load;
        _resolve = resolve ?? HostAddress.ResolveAsync;
        _hasRoute = hasRoute ?? HostAddress.HasRoute;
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
            if (!outbound.IsEnabled || !outbound.XrayAllowed)
            {
                await TakeOffAsync(outbound, ct).ConfigureAwait(false);
                var fault = outbound.XrayAllowed ? "" : "xray-outbound-access";
                return OutboundState.Missing(outbound.Name, fault);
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

        if (!outbound.IsEnabled || !outbound.XrayAllowed || !_ruled.ContainsKey(outbound.Mark))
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

        if (outbound.Kind == OutboundKind.Xray)
        {
            if (!outbound.XrayAllowed)
            {
                if (!_ruled.ContainsKey(outbound.Mark) && !_network.HasLink(outbound.Name))
                {
                    return false;
                }

                await WithdrawAsync(outbound, ct).ConfigureAwait(false);
                return true;
            }

            if (_xray?.IsRunning(outbound) == true && _network.HasLink(outbound.Name)
                && _network.IsUp(outbound.Name) && _ruled.ContainsKey(outbound.Mark))
            {
                return false;
            }

            _probes?.Forget(outbound.Name);
            var state = await ApplyAsync(outbound, ct).ConfigureAwait(false);
            return state.HasLink;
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
        if (outbound.Kind == OutboundKind.Xray && _xray is not null)
        {
            await _xray.StopAsync(outbound.Name, ct).ConfigureAwait(false);
        }
        await _network.ClearRouteAsync(outbound.Table, ct).ConfigureAwait(false);
        if (outbound.Kind != OutboundKind.Xray && _network.HasLink(outbound.Name))
        {
            await _network.RemoveLinkAsync(outbound.Name, ct).ConfigureAwait(false);
        }

        _paths.TryRemove(outbound.Name, out _);
        _attempts.TryRemove(outbound.Name, out _);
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
        if (outbound.Kind == OutboundKind.Xray)
        {
            if (!outbound.IsEnabled || !outbound.XrayAllowed)
            {
                var fault = outbound.XrayAllowed ? "" : "xray-outbound-access";
                return OutboundState.Missing(outbound.Name, fault) with { Counted = false };
            }

            var online = _xray?.IsRunning(outbound) == true && _network.HasLink(outbound.Name)
                && _network.IsUp(outbound.Name) && _ruled.ContainsKey(outbound.Mark);
            var reached = online && reading is { IsReached: true, LastSuccess: { } last }
                && now - last <= ProbeDefaults.FreshFor(outbound.ProbeEvery);
            var endpoint = outbound.Host + ":" + outbound.Port;
            var faultCode = online ? string.Empty : "xray-outbound-core";
            return new OutboundState(outbound.Name, online, endpoint, null, 0, 0, reached, faultCode, reading)
            {
                Counted = false,
            };
        }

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
    public IReadOnlyList<OutboundState> States(
        IReadOnlyList<OutboundConfig> outbounds,
        IReadOnlyList<Balancer>? groups = null)
    {
        ArgumentNullException.ThrowIfNull(outbounds);

        var measure = groups?.Any(group => group.IsEnabled && group.Strategy == BalanceStrategy.LeastLoad) == true;
        var load = measure ? _load?.Read() : null;
        return [.. outbounds.Select(outbound =>
        {
            var state = State(outbound);
            return load is not null && HasRule(outbound.Mark)
                ? state with { Connections = load.GetValueOrDefault(outbound.Mark) }
                : state;
        })];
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
        if (outbound.Kind == OutboundKind.Xray)
        {
            var runtime = _xray ?? throw new InvalidOperationException("xray-outbound-core");
            var applied = false;
            try
            {
                await runtime.StartAsync(outbound, ct).ConfigureAwait(false);
                var tunMtu = await _network.UpAsync(outbound.Name, outbound.Address, outbound.Mtu, ct).ConfigureAwait(false);
                await _network.RouteAsync(outbound.Name, outbound.Table, tunMtu, ct).ConfigureAwait(false);
                applied = true;
            }
            finally
            {
                if (!applied)
                {
                    await runtime.StopAsync(outbound.Name, CancellationToken.None).ConfigureAwait(false);
                }
            }

            return;
        }

        var previous = _network.HasLink(outbound.Name)
            ? _devices.Find(outbound.Name)?.Peers.FirstOrDefault(one => one.PublicKey == outbound.PeerKey)
            : null;
        var (server, addresses) = await ServerAsync(outbound, previous, ct).ConfigureAwait(false);
        var update = OutboundDevice.Update(outbound, server);
        var replace = Differs(outbound.Name, update.Obfuscation);
        if (replace)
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
        if (outbound.UsesProxy
            ? _carriers?.CanChangeAddress(outbound.Name) == true
            : addresses.Length > 1 || HostAddress.IsName(outbound.Host))
        {
            var held = _attempts.GetValueOrDefault(outbound.Name);
            _attempts[outbound.Name] = !replace && held is not null && held.Matches(outbound) && held.Server.Equals(server)
                ? held with { Addresses = addresses }
                : new EndpointAttempt(outbound.Host, outbound.Port, outbound.PeerKey, server, addresses, null,
                    previous?.Endpoint?.Equals(server) == true ? null : previous?.LastHandshake,
                    previous?.RxBytes ?? 0, previous?.TxBytes ?? 0);
        }
        else
        {
            _attempts.TryRemove(outbound.Name, out _);
        }
    }

    /// <summary>
    /// Tries the next address after a tunnel stops answering.
    /// </summary>
    public async Task<bool> TryAlternateAddressAsync(OutboundConfig outbound, CancellationToken ct)
    {
        if (!outbound.IsEnabled || PathChanged(outbound)
            || !_attempts.TryGetValue(outbound.Name, out var attempt) || !attempt.Matches(outbound)
            || !_network.HasLink(outbound.Name) || !_network.IsUp(outbound.Name)
            || _devices.Find(outbound.Name)?.Peers.FirstOrDefault(one => one.PublicKey == outbound.PeerKey) is not { } peer)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        if (peer.RxBytes != attempt.RxBytes
            || peer.LastHandshake != attempt.PreviousHandshake && OutboundDevice.Alive(peer.LastHandshake, now))
        {
            _attempts[outbound.Name] = attempt with { Since = null, RxBytes = peer.RxBytes, TxBytes = peer.TxBytes };
            return false;
        }

        if (attempt.Since is not { } since)
        {
            if (outbound.Keepalive > 0 || outbound.Probe.Length > 0 || peer.TxBytes != attempt.TxBytes)
            {
                _attempts[outbound.Name] = attempt with { Since = now };
            }

            return false;
        }

        if (now - since < AddressWait)
        {
            return false;
        }

        var server = attempt.Server;
        if (outbound.UsesProxy)
        {
            if (_carriers?.TryAlternateAddress(outbound.Name) != true)
            {
                return false;
            }
        }
        else
        {
            var addresses = await HostAddress.RefreshAsync(outbound.Host, attempt.Addresses, _resolve, ct).ConfigureAwait(false);
            attempt = attempt with { Addresses = addresses, Since = now };
            _attempts[outbound.Name] = attempt;

            var latest = _devices.Find(outbound.Name)?.Peers.FirstOrDefault(one => one.PublicKey == outbound.PeerKey);
            if (latest is null || latest.LastHandshake != peer.LastHandshake || latest.RxBytes != peer.RxBytes
                || !Equals(latest.Endpoint, peer.Endpoint))
            {
                return false;
            }

            var current = Array.IndexOf(addresses, peer.Endpoint?.Address ?? server.Address);
            var next = addresses.Skip(current + 1).Concat(addresses.Take(Math.Max(0, current)))
                .Select(address => new IPEndPoint(address, outbound.Port)).FirstOrDefault(_hasRoute);
            if (next is null)
            {
                return false;
            }

            server = next;
            _devices.Apply(new AwgUpdate
            {
                Name = outbound.Name,
                Peers = [new AwgPeerUpdate { PublicKey = outbound.PeerKey, Endpoint = server, UpdateOnly = true }],
            });
        }

        _attempts[outbound.Name] = attempt with { Server = server, Since = now, PreviousHandshake = peer.LastHandshake };
        return true;
    }

    private sealed record EndpointAttempt(string Host, int Port, string PeerKey, IPEndPoint Server, IPAddress[] Addresses,
        DateTimeOffset? Since, DateTimeOffset? PreviousHandshake, ulong RxBytes, ulong TxBytes)
    {
        public bool Matches(OutboundConfig outbound) => Host == outbound.Host && Port == outbound.Port && PeerKey == outbound.PeerKey;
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

    private async Task<(IPEndPoint Endpoint, IPAddress[] Addresses)> ServerAsync(
        OutboundConfig outbound, AwgPeer? previous, CancellationToken ct)
    {
        if (!outbound.UsesProxy)
        {
            _carriers?.Withdraw(outbound.Name);
            var held = _attempts.GetValueOrDefault(outbound.Name);
            if (held is not null && held.Matches(outbound) && held.Addresses.Length > 0
                && previous?.Endpoint is { } live
                && OutboundDevice.Alive(previous.LastHandshake, _time.GetUtcNow()))
            {
                return (live, held.Addresses);
            }

            var addresses = await _resolve(outbound.Host, ct).ConfigureAwait(false);
            if (previous?.Endpoint is { } endpoint && endpoint.Port == outbound.Port && addresses.Contains(endpoint.Address))
            {
                return (endpoint, addresses);
            }

            var first = addresses.Select(address => new IPEndPoint(address, outbound.Port)).FirstOrDefault(_hasRoute);
            return (first ?? new IPEndPoint(addresses[0], outbound.Port), addresses);
        }

        var carriers = _carriers
            ?? throw new HostNetworkException($"'{outbound.Name}' asks for a websocket the panel does not carry");
        var port = await carriers.RaiseAsync(outbound, ct).ConfigureAwait(false);

        return (new IPEndPoint(IPAddress.Loopback, port), []);
    }
}
