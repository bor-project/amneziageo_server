using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Proxy;

namespace AmneziaGeo.Server.Api.Proxies;

internal sealed record PackageQuicRoute(
    long Id,
    string Key,
    string Name,
    string Host,
    int Port,
    string Path,
    string ServerName,
    string Pin,
    bool AllowAnonymous,
    ProxyTargets? Manual,
    ProxyTargets? Effective,
    string[] Installed);

internal sealed record PackageQuicStatus(DateTimeOffset Updated, DateTimeOffset SnappedAt, PackageQuicRoute[] Routes);
internal sealed record PackageQuicAccess(long Id, string Key, LinkedProxyCredential[] Credentials);
internal sealed record PackageQuicLease(DateTimeOffset ExpiresAt, PackageQuicAccess[] Proxies);

internal static class PackageLinkedQuicState
{
    internal const string Panel = "linked-quic-panel.json";
    internal const string Standalone = "linked-quic-standalone.json";
    private const string Status = "linked-quic-status.json";
    internal static readonly TimeSpan LeaseLifetime = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(5);

    internal static async Task<IReadOnlyDictionary<long, LinkedProxyCredential[]>> ReadRuntimeAsync(
        string state,
        ProxyCatalog configured,
        ProxyCatalog effective,
        DateTimeOffset now,
        ILogger logger,
        CancellationToken ct)
    {
        var overrides = new List<PackageQuicAccess>();
        foreach (var name in new[] { Panel, Standalone })
        {
            var lease = await ReadLeaseAsync(state, name, now, logger, ct).ConfigureAwait(false);
            if (lease is not null)
            {
                overrides.AddRange(lease.Proxies);
            }
        }

        var result = new Dictionary<long, LinkedProxyCredential[]>();
        var quic = effective.Proxies.Where(proxy => proxy.Transport == "quic").ToDictionary(proxy => proxy.Id);
        foreach (var route in configured.Proxies.Where(route => quic.ContainsKey(route.Id)))
        {
            var proxy = quic[route.Id];
            var key = PackageUdpTargetCatalog.Key(route);
            var credentials = overrides.Where(item => item.Id == route.Id && item.Key == key)
                .SelectMany(item => item.Credentials)
                .Where(item => ProxyTargetRules.Allows(proxy.Targets, item.Target.Host, item.Target.Port)
                    && !ProxyTargetRules.AllowsAnonymous(proxy.Targets, item.Target.Host, item.Target.Port, proxy.AllowAnonymous))
                .Distinct().Take(4096).ToArray();
            if (credentials.Length > 0)
            {
                result.Add(route.Id, credentials);
            }
        }

        return result;
    }

    internal static async Task WriteRuntimeAsync(
        string state,
        ProxyCatalog configured,
        ProxyCatalog effective,
        IReadOnlySet<long> running,
        IReadOnlyDictionary<long, LinkedProxyCredential[]> credentials,
        IReadOnlyDictionary<long, string> pins,
        DateTimeOffset updated,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var routes = new List<PackageQuicRoute>();
        var byId = configured.Proxies.ToDictionary(proxy => proxy.Id);
        var active = effective.Proxies.Where(proxy => proxy.Transport == "quic" && running.Contains(proxy.Id));
        foreach (var proxy in active)
        {
            var host = FederationCatalogContract.Host(proxy.Host);
            if (host is null || !pins.TryGetValue(proxy.Id, out var pin))
            {
                continue;
            }

            var original = byId[proxy.Id];
            var key = PackageUdpTargetCatalog.Key(original);
            var serverName = proxy.ServerName.Length > 0 ? proxy.ServerName : host;
            var linked = credentials.GetValueOrDefault(proxy.Id) ?? [];
            var installed = linked.Select(item => Fingerprint(item.Credential)).ToArray();
            var name = proxy.Name.Trim();
            var route = new PackageQuicRoute(proxy.Id, key, name, host, proxy.Port, proxy.Path, serverName,
                pin, proxy.AllowAnonymous, original.Targets, proxy.Targets, installed);
            routes.Add(route);
        }

        var file = Path.Combine(state, Status);
        if (routes.Count == 0)
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
            return;
        }

        var status = new PackageQuicStatus(updated, now, [.. routes]);
        await ProxyCatalog.WriteAsync(file, status, ct).ConfigureAwait(false);
    }

    internal static async Task<PackageQuicStatus?> ReadStatusAsync(
        string state,
        DateTimeOffset now,
        ILogger logger,
        CancellationToken ct)
    {
        var file = Path.Combine(state, Status);
        var status = await ReadAsync<PackageQuicStatus>(file, logger, ct).ConfigureAwait(false);
        return status is { Routes.Length: <= 128 } && status.SnappedAt <= now + SnapshotLifetime
            && status.SnappedAt > now - SnapshotLifetime
            && status.Routes.All(route => route is { Id: > 0, Key.Length: 64, Installed.Length: <= 4096 })
            && status.Routes.Select(route => route.Id).Distinct().Count() == status.Routes.Length ? status : null;
    }

    internal static async Task<PackageQuicLease?> ReadLeaseAsync(
        string state,
        string name,
        DateTimeOffset now,
        ILogger logger,
        CancellationToken ct)
    {
        var file = Path.Combine(state, name);
        var lease = await ReadAsync<PackageQuicLease>(file, logger, ct).ConfigureAwait(false);
        return lease is { Proxies.Length: <= 128 } && lease.ExpiresAt > now
            && lease.ExpiresAt <= now + LeaseLifetime + SnapshotLifetime
            && lease.Proxies.All(item => item is { Id: > 0, Key.Length: 64, Credentials.Length: <= 4096 }
                && item.Credentials.All(Valid)) ? lease : null;
    }

    private static bool Valid(LinkedProxyCredential? entry) =>
        entry is { Peer: var peer, Credential: { } secret, Target: { } target } && peer != Guid.Empty
        && FederationProtocol.ValidToken(entry.Link) && Guid.TryParseExact(secret, "D", out var id) && id != Guid.Empty
        && ProxyAccess.IsNamedCredential(secret)
        && FederationProxyOffers.TryTarget(target.Host, target.Port, out var normalized) && normalized == target;

    internal static string Fingerprint(string credential)
    {
        var bytes = Encoding.UTF8.GetBytes(credential);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static async Task<T?> ReadAsync<T>(string file, ILogger logger, CancellationToken ct)
    {
        if (!File.Exists(file))
        {
            return default;
        }

        try
        {
            var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            return text.Length <= 4_194_304 ? JsonSerializer.Deserialize<T>(text, ProxyCatalog.Json) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(ex, "The package QUIC state could not be read");
            return default;
        }
    }
}
