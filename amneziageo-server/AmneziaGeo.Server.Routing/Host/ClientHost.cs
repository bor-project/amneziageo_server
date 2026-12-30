using System.Net.Sockets;
using AmneziaGeo.Server.Routing.Udp;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Routing.Traffic;

namespace AmneziaGeo.Server.Routing.Host;

/// <summary>
/// What putting the clients of an endpoint on the host produced.
/// </summary>
/// <param name="IsDone">Whether the host took the clients.</param>
/// <param name="Message">What the host answered when it refused.</param>
public sealed record ClientSync(bool IsDone, string Message)
{
    /// <summary>
    /// The answer of a host that took the clients.
    /// </summary>
    public static readonly ClientSync Done = new(true, string.Empty);
}

/// <summary>
/// Puts the clients the panel holds on the interface of an endpoint.
/// </summary>
public sealed class ClientHost
{
    private readonly IHostNetwork _network;

    private readonly IAwgDevices _devices;

    private readonly InterfaceFile _file;

    private readonly TimeProvider _time;

    private readonly TrafficLedger? _ledger;
    private readonly UdpPorts? _udp;

    private readonly EndpointRuntime? _runtime;
    private readonly IAwgAdmission? _admission;

    private readonly Lock _counterSync = new();

    private readonly SemaphoreSlim _operations = new(1, 1);

    /// <summary>
    /// ctor
    /// </summary>
    public ClientHost(
        IHostNetwork network,
        IAwgDevices devices,
        InterfaceFile file,
        TimeProvider? time = null,
        TrafficLedger? ledger = null,
        UdpPorts? udp = null,
        EndpointRuntime? runtime = null,
        IAwgAdmission? admission = null)
    {
        _network = network;
        _devices = devices;
        _file = file;
        _time = time ?? TimeProvider.System;
        _ledger = ledger;
        _udp = udp;
        _runtime = runtime;
        _admission = admission;
    }

    public Func<ServerConfig, IReadOnlyList<TunnelClient>, CancellationToken, Task<BandwidthSync>>? PrepareLimits { get; set; }

    /// <summary>
    /// Puts the clients of an endpoint that are on and within their daily limit on its interface and into the file the
    /// host boots from.
    /// </summary>
    public async Task<ClientSync> SyncAsync(
        ServerConfig config,
        IReadOnlyList<TunnelClient> clients,
        IReadOnlyList<string> gone,
        CancellationToken ct,
        bool allowDisabled = false)
    {
        await _operations.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SyncCoreAsync(config, clients, gone, ct, allowDisabled).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    private async Task<ClientSync> SyncCoreAsync(
        ServerConfig config,
        IReadOnlyList<TunnelClient> clients,
        IReadOnlyList<string> gone,
        CancellationToken ct,
        bool allowDisabled)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(gone);

        try
        {
            var restricted = _admission is null || clients.Count == 0
                ? null
                : await _admission.ReadAsync(ct).ConfigureAwait(false);
            var boot = ForStartup(clients, restricted);
            if (_runtime?.Running == false)
            {
                var saved = Laid(boot);
                await _file.WriteAsync(config, saved, ct).ConfigureAwait(false);

                return ClientSync.Done;
            }

            var shaping = PrepareLimits is null ? new BandwidthSync(true, string.Empty)
                : await PrepareLimits(config, clients, ct).ConfigureAwait(false);
            if (!_network.HasLink(config.Name))
            {
                var saved = Laid(boot);
                await _file.WriteAsync(config, saved, ct).ConfigureAwait(false);
                return allowDisabled && !config.IsEnabled
                    ? ClientSync.Done : new ClientSync(false, $"the host carries no interface called '{config.Name}'");
            }

            var counterGate = _ledger?.CounterGate ?? _counterSync;
            lock (counterGate)
            {
                var laid = Laid(clients);
                var reset = EnforceAdmission(config, laid, restricted);
                var away = laid.Where(client => !client.IsEnabled || reset.Contains(client.Id))
                    .Select(client => client.PublicKey).Concat(gone);
                var removal = ClientDevice.Away(config, away);
                _devices.Apply(removal);
                foreach (var client in laid.Where(client => !client.IsEnabled || reset.Contains(client.Id)))
                {
                    _ledger?.ForgetCounters(client.Id);
                }
                var update = ClientDevice.Update(config, laid);
                _devices.Apply(update);
            }

            var startup = Laid(boot);
            await _file.WriteAsync(config, startup, ct).ConfigureAwait(false);
            return shaping.IsDone ? ClientSync.Done : new ClientSync(false, shaping.Message);
        }
        catch (Exception ex)
            when (ex is NetlinkException or SocketException or IOException or UnauthorizedAccessException
                or InvalidOperationException)
        {
            return new ClientSync(false, ex.Message);
        }
    }

    /// <summary>
    /// Returns what the host holds for every client of an endpoint.
    /// </summary>
    public IReadOnlyList<ClientState> States(ServerConfig config, IReadOnlyList<TunnelClient> clients)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(clients);

        var peers = Peers(config);
        if (peers is null)
        {
            return [.. clients.Select(ClientState.Missing)];
        }

        var now = _time.GetUtcNow();

        return [.. clients.Select(client => ClientState.Of(client, peers.GetValueOrDefault(client.PublicKey), now))];
    }

    /// <summary>
    /// Returns the peers the interface of an endpoint carries that the panel does not hold.
    /// </summary>
    public IReadOnlyList<string> Stale(ServerConfig config, IReadOnlyList<TunnelClient> clients)
    {
        ArgumentNullException.ThrowIfNull(config);

        var peers = Peers(config);

        return peers is null ? [] : ClientDevice.Stale(peers.Keys, clients);
    }

    private static IReadOnlyList<TunnelClient> ForStartup(
        IReadOnlyList<TunnelClient> clients,
        IReadOnlyDictionary<long, string?>? restricted)
    {
        if (restricted is not { Count: > 0 })
        {
            return clients;
        }

        return clients.Where(client => !restricted.ContainsKey(client.Id)).ToArray();
    }

    private HashSet<long> EnforceAdmission(
        ServerConfig config,
        TunnelClient[] clients,
        IReadOnlyDictionary<long, string?>? restricted)
    {
        var reset = new HashSet<long>();
        if (restricted is not { Count: > 0 })
        {
            return reset;
        }

        var previous = default(Dictionary<string, AwgPeer>);
        for (var index = 0; index < clients.Length; index++)
        {
            var client = clients[index];
            if (!client.IsEnabled || !restricted.TryGetValue(client.Id, out var key))
            {
                continue;
            }

            if (string.IsNullOrEmpty(key))
            {
                clients[index] = client with { IsEnabled = false };
                continue;
            }

            previous ??= Peers(config) ?? [];
            if (previous.TryGetValue(client.PublicKey, out var peer) && peer.PresharedKey != key)
            {
                reset.Add(client.Id);
            }

            clients[index] = client with { PresharedKey = key };
        }

        return reset;
    }

    private TunnelClient[] Laid(IReadOnlyList<TunnelClient> clients) =>
    [
        .. clients.Select(client =>
            client.IsEnabled && _ledger?.IsSpent(client) == true ? client with { IsEnabled = false } : client)
    ];

    private Dictionary<string, AwgPeer>? Peers(ServerConfig config)
    {
        try
        {
            var device = _devices.Find(config.Name);

            return device?.Peers.Select(peer => peer.Endpoint is { } endpoint && _udp is not null
                ? peer with { Endpoint = _udp.Public(config.Name, endpoint) } : peer).ToDictionary(peer => peer.PublicKey, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is NetlinkException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
