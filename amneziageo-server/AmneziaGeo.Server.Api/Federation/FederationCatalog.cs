using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Updates;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationCatalog(string Role, bool Available, FederationCatalogItem[] Items);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationCatalogItem(
    string Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Address = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Port = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Version = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Channel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Platform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Architecture = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Bytes = null);

internal sealed class FederationCatalogs(
    AppDbContext db,
    EndpointRuntime vpn,
    IHostNetwork network,
    ClientUpdateState updates,
    SubscriptionState subscriptions,
    ComponentRuntime components,
    ILogger<FederationCatalogs> logger)
{
    internal const int MaxItems = 24;
    private const int ReleasesPerChannel = 8;
    private const int ArtifactsPerChannel = MaxItems / 3;

    internal async Task<FederationCatalog[]> ReadAsync(IEnumerable<string> roles, CancellationToken ct)
    {
        var requested = roles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var standalone = requested.Contains("updates", StringComparer.Ordinal) && updates.Store is null
            || requested.Contains("subscriptions", StringComparer.Ordinal) && !LocalSubscription();
        var installed = standalone ? await ComponentsAsync(ct).ConfigureAwait(false) : ComponentCatalog.Empty;
        var catalogs = new List<FederationCatalog>(requested.Length);
        foreach (var role in requested)
        {
            ct.ThrowIfCancellationRequested();
            catalogs.Add(role switch
            {
                "amnezia" => await ReadVpnAsync(ct).ConfigureAwait(false),
                "updates" => ReadUpdates(installed.Updates, ct),
                "subscriptions" => ReadSubscriptions(installed.Subscriptions),
                _ => throw new ArgumentOutOfRangeException(nameof(roles)),
            });
        }

        return [.. catalogs];
    }

    private async Task<FederationCatalog> ReadVpnAsync(CancellationToken ct)
    {
        if (vpn.Status is not { Running: true, Settled: true })
        {
            return new FederationCatalog("amnezia", false, []);
        }

        var endpoints = db.Configs.AsNoTracking()
            .Where(config => config.IsEnabled && !config.UdpPrivate && config.Host != string.Empty)
            .OrderBy(config => config.Id)
            .Select(config => new { config.Id, config.Host, config.ListenPort, config.Name })
            .AsAsyncEnumerable();
        var items = new List<FederationCatalogItem>(MaxItems);
        await foreach (var endpoint in endpoints.WithCancellation(ct).ConfigureAwait(false))
        {
            if (endpoint.Id > 0 && Host(endpoint.Host) is { } address && Port(endpoint.ListenPort) && network.IsUp(endpoint.Name))
            {
                items.Add(new FederationCatalogItem(endpoint.Id.ToString(CultureInfo.InvariantCulture), address, endpoint.ListenPort));
                if (items.Count == MaxItems)
                {
                    break;
                }
            }
        }

        return new FederationCatalog("amnezia", items.Count > 0, [.. items]);
    }

    private FederationCatalog ReadUpdates(ComponentStatus standalone, CancellationToken ct)
    {
        if (updates.Current is { IsEnabled: true, Own: true } && updates.Store is { } store && updates.Fault.Length == 0)
        {
            try
            {
                return new FederationCatalog("updates", true, ReadReleases(store, ct));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "The client release catalog is unavailable");
            }
        }

        return new FederationCatalog("updates", RunningStandalone(standalone), []);
    }

    internal static FederationCatalogItem[] ReadReleases(ReleaseStore store, CancellationToken ct)
    {
        var directory = Path.Combine(store.Directory, ReleaseStore.Folder);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var tags = Directory.EnumerateDirectories(directory)
            .Select(path => ReleaseTag.TryParse(Path.GetFileName(path), out var tag) ? tag : null)
            .OfType<ReleaseTag>()
            .Distinct()
            .OrderDescending()
            .ToArray();
        return
        [
            .. ReleaseChannel.All.SelectMany(channel => ReadChannel(
                store, tags.Where(tag => tag.Channel == channel).Take(ReleasesPerChannel), ct)),
        ];
    }

    private static FederationCatalogItem[] ReadChannel(ReleaseStore store, IEnumerable<ReleaseTag> tags, CancellationToken ct)
    {
        var result = new List<FederationCatalogItem>(ArtifactsPerChannel);
        var platforms = new HashSet<(string Platform, string Architecture)>();
        foreach (var tag in tags)
        {
            ct.ThrowIfCancellationRequested();
            var name = tag.ToString();
            if (store.ResolveIn(name, ReleaseManifest.FileName) is not { } path || ReadManifest(path) is not { } manifest
                || manifest.Channel != tag.Channel || manifest.Version != tag.Version.ToString())
            {
                continue;
            }

            var directory = Path.GetDirectoryName(path)!;
            foreach (var installer in manifest.Installers)
            {
                if (installer is null || ReleaseSlots.Find(tag.Version, installer.Name) is not { IsPatch: false } slot
                    || slot.Platform != installer.Platform || slot.Arch != installer.Arch || slot.Variant != installer.Variant
                    || !FileDigest(installer.Sha256) || !FileBytes(installer.Size))
                {
                    continue;
                }

                var artifact = new FileInfo(Path.Combine(directory, slot.Name));
                if (artifact.Exists && artifact.Length == installer.Size && platforms.Add((slot.Platform, slot.Arch)))
                {
                    result.Add(new FederationCatalogItem(name + ":" + slot.Name, Version: manifest.Version, Channel: tag.Channel,
                        Platform: slot.Platform, Architecture: slot.Arch, Sha256: installer.Sha256, Bytes: installer.Size));
                    if (result.Count == ArtifactsPerChannel)
                    {
                        return [.. result];
                    }
                }
            }
        }

        return [.. result];
    }

    private static ReleaseManifest? ReadManifest(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > ReleaseManifest.MaxSize)
        {
            return null;
        }

        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return ReleaseManifest.Parse(Encoding.UTF8.GetString(bytes));
    }

    private FederationCatalog ReadSubscriptions(ComponentStatus standalone)
    {
        var settings = subscriptions.Current;
        if (!LocalSubscription())
        {
            return new FederationCatalog("subscriptions", RunningStandalone(standalone), []);
        }

        return new FederationCatalog("subscriptions", true,
            [new FederationCatalogItem("service", Port: settings.Separate && Port(settings.Port) ? settings.Port : null)]);
    }

    private bool LocalSubscription() => subscriptions.Current.IsEnabled && subscriptions.Fault.Length == 0;

    private static bool RunningStandalone(ComponentStatus status) =>
        status is { Installed: true, State: "running", Kind: "docker" or "package" };

    private async Task<ComponentCatalog> ComponentsAsync(CancellationToken ct)
    {
        try
        {
            return await components.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HostNetworkException or JsonException or IOException or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Standalone catalog availability could not be read");
            return ComponentCatalog.Empty;
        }
    }

    internal static bool Valid(FederationCatalog[]? catalogs) => catalogs is { Length: <= 3 }
        && catalogs.All(ValidRole)
        && catalogs.Select(catalog => catalog.Role).Distinct(StringComparer.Ordinal).Count() == catalogs.Length;

    private static bool ValidRole(FederationCatalog? catalog) => catalog is not null
        && catalog.Role is "amnezia" or "updates" or "subscriptions"
        && catalog.Items is { Length: <= MaxItems }
        && (catalog.Available || catalog.Items.Length == 0)
        && (catalog.Role != "subscriptions" || catalog.Items.Length <= 1)
        && catalog.Items.All(item => ValidItem(catalog.Role, item))
        && catalog.Items.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() == catalog.Items.Length;

    private static bool ValidItem(string role, FederationCatalogItem? item)
    {
        if (item?.Id is not { Length: > 0 and <= 128 })
        {
            return false;
        }

        if (role == "updates")
        {
            var separator = item.Id.IndexOf(':', StringComparison.Ordinal);
            return item.Address is null && item.Port is null && separator > 0
                && ReleaseTag.TryParse(item.Id[..separator], out var tag) && tag.ToString() == item.Id[..separator]
                && item.Channel == tag.Channel && item.Version == tag.Version.ToString()
                && ReleaseSlots.Find(tag.Version, item.Id[(separator + 1)..]) is { IsPatch: false } slot
                && item.Platform == slot.Platform && item.Architecture == slot.Arch
                && FileDigest(item.Sha256) && FileBytes(item.Bytes);
        }

        var metadata = item.Version is null && item.Channel is null && item.Platform is null
            && item.Architecture is null && item.Sha256 is null && item.Bytes is null;
        return metadata && (role == "amnezia"
            ? long.TryParse(item.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                && id > 0 && id.ToString(CultureInfo.InvariantCulture) == item.Id
                && Host(item.Address) is { } host && host == item.Address && Port(item.Port)
            : item.Id == "service" && item.Address is null && (item.Port is null || Port(item.Port)));
    }

    private static bool FileDigest(string? sha256) => sha256 is { Length: 64 } && sha256.All(Uri.IsHexDigit);

    private static bool FileBytes(long? bytes) => bytes is > 0 and <= ReleaseStore.MaxFileBytes;

    private static bool Port(int? port) => port is > 0 and <= 65535;

    private static string? Host(string? host)
    {
        if (string.IsNullOrEmpty(host) || host.Contains('%', StringComparison.Ordinal)
            || ConfigRules.CheckHost(host) is not null)
        {
            return null;
        }

        if (IPAddress.TryParse(host, out var address))
        {
            var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            var usable = normalized.AddressFamily == AddressFamily.InterNetwork
                ? normalized.GetAddressBytes()[0] is > 0 and < 224
                : !normalized.Equals(IPAddress.IPv6Any) && !normalized.IsIPv6LinkLocal && !normalized.IsIPv6Multicast;
            return usable && !IPAddress.IsLoopback(normalized) ? normalized.ToString() : null;
        }

        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            ? null : host.ToLowerInvariant();
    }
}
