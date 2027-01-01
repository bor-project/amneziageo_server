using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Core.Proxy;

namespace AmneziaGeo.Server.Api.Proxies;

internal sealed record PackageUdpChoice(long Id, string Name, string Key, ProxyTargets Manual);

internal sealed record PackageUdpOverlay(int Version, DateTimeOffset ExpiresAt, PackageUdpGrant[] Proxies);

internal sealed record PackageUdpGrant(long Id, string Key, ProxyDestination[] Destinations);

internal static class PackageUdpTargetCatalog
{
    internal const string FileName = "federation-udp-targets.json";
    internal const int Version = 1;
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    internal static PackageUdpChoice[] Choices(ProxyCatalog catalog, IReadOnlySet<long> running)
    {
        var choices = new List<PackageUdpChoice>();
        foreach (var proxy in catalog.Proxies)
        {
            if (!running.Contains(proxy.Id) || proxy.Targets is not { Restricted: true, Local: false }
                || !ProxyTargetRules.TryNormalize(proxy.Targets, out var manual) || manual is null)
            {
                continue;
            }

            var key = Key(proxy);
            choices.Add(new PackageUdpChoice(proxy.Id, proxy.Name, key, manual));
        }

        return [.. choices];
    }

    internal static async Task<PackageUdpOverlay?> ReadAsync(
        string state,
        DateTimeOffset now,
        ILogger logger,
        CancellationToken ct)
    {
        var file = Path.Combine(state, FileName);
        if (!File.Exists(file))
        {
            return null;
        }

        try
        {
            var text = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            if (text.Length > 4_194_304)
            {
                return null;
            }

            var overlay = JsonSerializer.Deserialize<PackageUdpOverlay>(text, ProxyCatalog.Json);
            return overlay is { Version: Version, Proxies.Length: <= 128 }
                && overlay.ExpiresAt > now && overlay.ExpiresAt <= now + Lease
                && overlay.Proxies.All(item => item is { Id: > 0, Key.Length: 64, Destinations.Length: > 0 })
                && overlay.Proxies.Select(item => item.Id).Distinct().Count() == overlay.Proxies.Length
                ? overlay : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogDebug(ex, "The package proxy UDP grants could not be read");
            return null;
        }
    }

    internal static ProxyCatalog Apply(ProxyCatalog catalog, PackageUdpOverlay? overlay)
    {
        if (overlay is null)
        {
            return catalog;
        }

        var grants = overlay.Proxies.ToDictionary(item => item.Id);
        var proxies = new List<ProxyServiceEntry>(catalog.Proxies.Count);
        foreach (var proxy in catalog.Proxies)
        {
            if (grants.TryGetValue(proxy.Id, out var grant) && ProxyTargetRules.TryNormalize(proxy.Targets, out var manual)
                && manual is { Restricted: true, Local: false } && grant.Key == Key(proxy))
            {
                var combined = new ProxyTargets(true, [.. manual.Destinations, .. grant.Destinations]);
                if (ProxyTargetRules.TryNormalize(combined, out var normalized))
                {
                    proxies.Add(proxy with { Targets = normalized });
                    continue;
                }
            }

            proxies.Add(proxy);
        }

        return catalog with { Proxies = proxies };
    }

    private static string Key(ProxyServiceEntry proxy)
    {
        var route = FormattableString.Invariant($"{proxy.Transport}\n{proxy.Host}\n{proxy.Port}\n{proxy.ListenPort}\n{proxy.Path}");
        var bytes = Encoding.UTF8.GetBytes(route);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }
}
