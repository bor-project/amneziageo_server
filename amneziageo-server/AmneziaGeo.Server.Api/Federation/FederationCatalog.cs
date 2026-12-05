using System.Globalization;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Updates;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class FederationCatalogs(
    AppDbContext db,
    EndpointRuntime vpn,
    IHostNetwork network,
    ClientUpdateState updates,
    SubscriptionState subscriptions,
    ComponentRuntime components,
    ILogger<FederationCatalogs> logger) : IFederationCatalogSource
{
    internal const int MaxItems = FederationCatalogContract.MaxItems;
    private const int ReleasesPerChannel = 8;
    private const int ArtifactsPerChannel = MaxItems / 3;

    public async Task<FederationCatalog[]> ReadAsync(IEnumerable<string> roles, CancellationToken ct)
    {
        var requested = roles.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var standalone = requested.Contains("updates", StringComparer.Ordinal) && updates.Store is null
            || requested.Any(role => role is "subscriptions" or "configs") && !LocalSubscription();
        var installed = standalone ? await ComponentsAsync(ct).ConfigureAwait(false) : ComponentCatalog.Empty;
        var catalogs = new List<FederationCatalog>(requested.Length);
        foreach (var role in requested)
        {
            ct.ThrowIfCancellationRequested();
            catalogs.Add(role switch
            {
                "amnezia" => await ReadVpnAsync(ct).ConfigureAwait(false),
                "updates" => ReadUpdates(installed.Updates, ct),
                "subscriptions" => ReadSubscriptionService(role, installed.Subscriptions),
                "configs" => ReadSubscriptionService(role, installed.Configs),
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
            if (endpoint.Id > 0 && FederationCatalogContract.Host(endpoint.Host) is { } address && FederationCatalogContract.Port(endpoint.ListenPort) && network.IsUp(endpoint.Name))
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
                    || !FederationCatalogContract.FileDigest(installer.Sha256) || !FederationCatalogContract.FileBytes(installer.Size))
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

    private FederationCatalog ReadSubscriptionService(string role, ComponentStatus standalone)
    {
        var settings = subscriptions.Current;
        if (!LocalSubscription())
        {
            return new FederationCatalog(role, RunningStandalone(standalone), []);
        }

        return new FederationCatalog(role, true,
            [new FederationCatalogItem("service", Port: settings.Separate && FederationCatalogContract.Port(settings.Port) ? settings.Port : null)]);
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

    internal static bool Valid(FederationCatalog[]? catalogs) => FederationCatalogContract.Valid(catalogs);
}
