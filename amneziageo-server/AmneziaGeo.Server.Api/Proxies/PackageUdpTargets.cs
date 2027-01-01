using System.Text.Json;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Proxies;

internal sealed class PackageUdpTargets
{
    private sealed record Snapshot(DateTimeOffset Updated, PackageUdpChoice[]? UdpTargets);

    private readonly string _state;
    private readonly TimeProvider _time;
    private readonly ILogger<PackageUdpTargets> _logger;
    private readonly IServiceScopeFactory _scopes;
    private readonly SemaphoreSlim _publication = new(1);

    /// <summary>
    /// ctor
    /// </summary>
    public PackageUdpTargets(
        TimeProvider time,
        ILogger<PackageUdpTargets> logger,
        IServiceScopeFactory scopes)
        : this(time, logger, scopes, Environment.GetEnvironmentVariable("PROXY_STATE") ?? "/var/lib/amneziageo-proxy")
    {
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal PackageUdpTargets(
        TimeProvider time,
        ILogger<PackageUdpTargets> logger,
        IServiceScopeFactory scopes,
        string state)
    {
        _time = time;
        _logger = logger;
        _scopes = scopes;
        _state = state;
    }

    internal async Task<PackageUdpChoice[]> ChoicesAsync(CancellationToken ct)
    {
        var file = Path.Combine(_state, "status.json");
        if (!File.Exists(file))
        {
            return [];
        }

        try
        {
            var raw = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var snapshot = raw.Length <= 4_194_304 ? JsonSerializer.Deserialize<Snapshot>(raw, ProxyCatalog.Json) : null;
            var now = _time.GetUtcNow();
            return snapshot is { UdpTargets.Length: <= 128 } && snapshot.Updated <= now
                && snapshot.Updated > now.AddSeconds(-5) ? snapshot.UdpTargets : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "The package proxy UDP choices could not be read");
            return [];
        }
    }

    internal async Task PublishAsync(CancellationToken ct)
    {
        await _publication.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var store = scope.ServiceProvider.GetRequiredService<TransportProxyStore>();
            var grants = await store.ListPackageUdpTargetGrantsAsync(ct).ConfigureAwait(false);
            var path = Path.Combine(_state, PackageUdpTargetCatalog.FileName);
            if (grants.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            var choices = await ChoicesAsync(ct).ConfigureAwait(false);
            var active = grants.ToLookup(item => (item.ProxyId, item.ProxyKey));
            var overlays = new List<PackageUdpGrant>();
            foreach (var proxy in choices)
            {
                var sources = active[(proxy.Id, proxy.Key)];
                var targets = sources.Select(item => new ProxyDestination(item.Host, item.Port)).Distinct().ToArray();
                if (targets.Length != 0)
                {
                    overlays.Add(new PackageUdpGrant(proxy.Id, proxy.Key, targets));
                }
            }

            var expires = _time.GetUtcNow() + PackageUdpTargetCatalog.Lease;
            var overlay = new PackageUdpOverlay(PackageUdpTargetCatalog.Version, expires, [.. overlays]);
            await ProxyCatalog.WriteAsync(path, overlay, ct).ConfigureAwait(false);
        }
        finally
        {
            _publication.Release();
        }
    }
}

internal sealed class PackageUdpTargetWorker : BackgroundService
{
    private readonly PackageUdpTargets _targets;
    private readonly TimeProvider _time;
    private readonly ILogger<PackageUdpTargetWorker> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PackageUdpTargetWorker(PackageUdpTargets targets, TimeProvider time, ILogger<PackageUdpTargetWorker> logger)
    {
        _targets = targets;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(20);
        using var timer = new PeriodicTimer(interval, _time);
        do
        {
            try
            {
                await _targets.PublishAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "The package proxy UDP grants could not be applied");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
