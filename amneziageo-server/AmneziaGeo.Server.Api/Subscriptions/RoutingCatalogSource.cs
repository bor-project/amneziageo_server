using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Template;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record RoutingCatalogStamp(string State, string Revision, DateTimeOffset Updated);

internal sealed record RoutingCatalogFile(string Body, string Revision);

internal sealed class RoutingCatalogSource
{
    private readonly AppDbContext _db;
    private readonly PresetStore _presets;
    private readonly GeoStore _geo;
    private readonly ProfileRouteVersions _versions;

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingCatalogSource(
        AppDbContext db,
        PresetStore presets,
        GeoStore geo,
        TimeProvider? clock = null)
    {
        _db = db;
        _presets = presets;
        _geo = geo;
        _versions = new ProfileRouteVersions(db, clock);
    }

    internal async Task<RoutingCatalogStamp?> AnnounceAsync(
        Guid device,
        ClientTemplate? template,
        CancellationToken ct)
    {
        var key = $"catalog/{device:D}";
        var file = await ReadAsync(template, ct).ConfigureAwait(false);
        if (file is null)
        {
            var known = await _db.ProfileRouteVersions.AnyAsync(row => row.Id == key, ct).ConfigureAwait(false);
            if (!known)
            {
                return null;
            }
        }

        var state = file is null ? "removed" : "ready";
        var revision = file?.Revision ?? SubscriptionAnswer.ConfigRevision(string.Empty);
        var updated = await _versions.UpdateAsync(key, revision, ct).ConfigureAwait(false);
        return new RoutingCatalogStamp(state, revision, updated);
    }

    internal async Task<RoutingCatalogFile?> ReadAsync(ClientTemplate? template, CancellationToken ct)
    {
        if (template is not { Presets.Count: > 0 })
        {
            return null;
        }

        var presets = await PresetsAsync(template.Presets, ct).ConfigureAwait(false);
        var lists = PresetsOffer.Project(presets, template.PresetsOnly, string.Empty);
        var enabled = await SourcesAsync(ct).ConfigureAwait(false);
        var catalog = new { Presets = lists, Sources = enabled };
        var body = JsonSerializer.Serialize(catalog, FederationProtocol.Json);
        var revision = SubscriptionAnswer.ConfigRevision(body);
        return new RoutingCatalogFile(body, revision);
    }

    internal async Task<IReadOnlyList<RoutingPreset>> PresetsAsync(
        IReadOnlyList<long> ids,
        CancellationToken ct)
    {
        var presets = await _presets.ListAsync(ids, ct).ConfigureAwait(false);
        if (presets.Count != ids.Count)
        {
            throw new InvalidDataException("A routing preset assigned to the subscription is missing.");
        }

        return presets;
    }

    internal async Task<SourcesFeature> SourcesAsync(CancellationToken ct)
    {
        var sources = await _geo.ListAsync(ct).ConfigureAwait(false);
        var items = new List<SourceItem>();
        foreach (var source in sources)
        {
            if (!source.IsEnabled)
            {
                continue;
            }

            var digest = source.Sha256.Length == 64 ? source.Sha256 : null;
            var item = new SourceItem(source.Name, source.Kind, source.Url, Digest: digest);
            items.Add(item);
        }

        return new SourcesFeature(items);
    }
}
