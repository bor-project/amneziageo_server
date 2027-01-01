using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Proxies;

internal sealed record PackageLinkedQuicOptions(string State, string Lease);

internal sealed class PackageLinkedQuic : IFederationQuicSource
{
    private readonly PackageLinkedQuicOptions _options;
    private readonly LinkedProxyCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly ILogger<PackageLinkedQuic> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PackageLinkedQuic(
        PackageLinkedQuicOptions options,
        LinkedProxyCredentials credentials,
        TimeProvider time,
        ILogger<PackageLinkedQuic> logger)
    {
        _options = options;
        _credentials = credentials;
        _time = time;
        _logger = logger;
    }

    public async Task<FederationQuicOffer[]> ReadAsync(
        FederationExchangeState peer,
        ProxyDestination target,
        long[] ids,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var status = await PackageLinkedQuicState.ReadStatusAsync(_options.State, now, _logger, ct).ConfigureAwait(false);
        if (status is null || peer.Credentials is not { } link)
        {
            return [];
        }

        var lease = await PackageLinkedQuicState.ReadLeaseAsync(_options.State, _options.Lease, now, _logger, ct)
            .ConfigureAwait(false);
        var credentials = lease?.Proxies.ToLookup(item => (item.Id, item.Key));
        var offers = new List<FederationQuicOffer>();
        foreach (var route in status.Routes.Where(route => ids.Contains(route.Id)
            && ProxyTargetRules.Allows(route.Effective, target.Host, target.Port)))
        {
            var anonymous = ProxyTargetRules.AllowsAnonymous(route.Effective, target.Host, target.Port, route.AllowAnonymous);
            var credential = anonymous ? string.Empty : credentials?[(route.Id, route.Key)]
                .SelectMany(item => item.Credentials).FirstOrDefault(item =>
                    item.Peer == peer.Peer.Id && item.Link == link.LinkId && item.Target == target)?.Credential;
            if (credential is null)
            {
                continue;
            }

            if (!anonymous)
            {
                var hash = PackageLinkedQuicState.Fingerprint(credential);
                if (!route.Installed.Contains(hash, StringComparer.Ordinal))
                {
                    continue;
                }
            }

            var offer = new FederationQuicOffer(route.Id, route.Name, route.Host, route.Port, route.Path,
                route.ServerName, route.Pin, credential, anonymous, status.Updated);
            offers.Add(offer);
        }

        return [.. offers];
    }

    internal async Task PublishAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var status = await PackageLinkedQuicState.ReadStatusAsync(_options.State, now, _logger, ct).ConfigureAwait(false);
        var file = Path.Combine(_options.State, _options.Lease);
        var policies = status?.Routes.Where(route => ProxyTargetRules.HasProtectedTargets(route.Effective, route.AllowAnonymous))
            .Select(route => new PackageLinkedProxyPolicy(route.Id, route.Key, route.Manual, route.Effective, route.AllowAnonymous)).ToArray() ?? [];
        if (policies.Length == 0)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }

            return;
        }

        var key = await KeyAsync(_options.State, _options.Lease, ct).ConfigureAwait(false);
        try
        {
            var credentials = await _credentials.ReadPackageAsync(policies, key, ct).ConfigureAwait(false);
            var grants = policies.Where(route => credentials.ContainsKey(route.Id))
                .Select(route => new PackageQuicAccess(route.Id, route.Key, [.. credentials[route.Id].Take(4096)])).ToArray();
            var expires = _time.GetUtcNow() + PackageLinkedQuicState.LeaseLifetime;
            var lease = new PackageQuicLease(expires, grants);
            await ProxyCatalog.WriteAsync(file, lease, ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task<byte[]> KeyAsync(string state, string name, CancellationToken ct)
    {
        var file = Path.Combine(state, name + ".key");
        if (!File.Exists(file))
        {
            var seed = RandomNumberGenerator.GetBytes(32);
            try
            {
                var encoded = Convert.ToBase64String(seed);
                await ProxyCatalog.WriteAsync(file, encoded, ct).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(seed);
            }
        }

        var content = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
        var packed = JsonSerializer.Deserialize<string>(content, ProxyCatalog.Json);
        var key = new byte[32];
        if (packed is null || !Convert.TryFromBase64String(packed, key, out var size) || size != key.Length)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException("Invalid package QUIC publication key.");
        }

        return key;
    }
}

internal sealed class PackageLinkedQuicPublisher
{
    private readonly IServiceScopeFactory _scopes;
    private readonly SemaphoreSlim _gate = new(1);

    /// <summary>
    /// ctor
    /// </summary>
    public PackageLinkedQuicPublisher(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    internal async Task PublishAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var release = scope.ConfigureAwait(false);
            var package = scope.ServiceProvider.GetRequiredService<PackageLinkedQuic>();
            await package.PublishAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed class PackageLinkedQuicWorker : BackgroundService
{
    private readonly PackageLinkedQuicPublisher _publisher;
    private readonly TimeProvider _time;
    private readonly ILogger<PackageLinkedQuicWorker> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PackageLinkedQuicWorker(
        PackageLinkedQuicPublisher publisher,
        TimeProvider time,
        ILogger<PackageLinkedQuicWorker> logger)
    {
        _publisher = publisher;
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
                await _publisher.PublishAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "The package QUIC grants could not be published");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal static void Add(IServiceCollection services, string directory, string lease)
    {
        var options = new PackageLinkedQuicOptions(directory, lease);
        services.AddSingleton(options);
        services.AddScoped<PackageLinkedQuic>();
        services.AddSingleton<PackageLinkedQuicPublisher>();
        services.AddHostedService<PackageLinkedQuicWorker>();
    }
}
