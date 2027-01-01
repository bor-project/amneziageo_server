using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record PersonalPublisher(Guid Server, string Host, string Root, IReadOnlyList<string> Mirrors)
{
    internal bool OnDemand { get; init; }
    internal AccessProtocol? Protocol { get; init; }
    internal ClientTemplate? Template { get; init; }
    internal DelegatedFiles.Snapshot? Remote { get; init; }
}

internal sealed partial class PersonalPublication
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(5);
    private readonly AppDbContext _db;
    private readonly ILogger<PersonalPublication> _logger;
    private readonly PersonalRouteDelivery _delivery;
    private readonly RoutingCatalogSource _catalog;
    private readonly IPersonalFileSource _awg;
    private readonly IPersonalFileSource _xray;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalPublication(
        AppDbContext db,
        ILogger<PersonalPublication> logger,
        [FromKeyedServices(AccessProtocol.Awg)] IPersonalFileSource awg,
        [FromKeyedServices(AccessProtocol.Xray)] IPersonalFileSource xray,
        RoutingCatalogSource catalog,
        XrayStandIns? standIns = null,
        TimeProvider? clock = null)
    {
        _delivery = new PersonalRouteDelivery(db, standIns, clock);
        _catalog = catalog;
        _db = db;
        _logger = logger;
        _awg = awg;
        _xray = xray;
    }

    /// <summary>
    /// Проверяет назначение и содержимое запрошенного файла.
    /// </summary>
    internal async Task<PersonalResponse> DownloadAsync(
        PersonalPublisher publisher,
        Guid deviceId,
        PersonalDownload download,
        CancellationToken ct)
    {
        var row = await _db.PersonalProfiles.AsNoTracking().SingleOrDefaultAsync(
            p => p.Id == download.Profile && p.DeviceId == deviceId, ct).ConfigureAwait(false);
        if (row is null || !row.Allowed || row.Retiring || publisher.Protocol is { } protocol && row.Protocol != protocol)
        {
            return new PersonalResponse(StatusCodes.Status404NotFound);
        }

        if (row.Generation != download.Generation)
        {
            return new PersonalResponse(StatusCodes.Status412PreconditionFailed);
        }

        var file = await FileAsync(publisher, row, ct).ConfigureAwait(false);
        if (file is null)
        {
            return new PersonalResponse(StatusCodes.Status503ServiceUnavailable);
        }

        if (download.Kind == PersonalDownloadKind.RoutingCatalog)
        {
            var catalog = await _catalog.ReadAsync(publisher.Template, ct).ConfigureAwait(false);
            return catalog is not null && catalog.Revision == download.Revision
                ? new PersonalResponse(StatusCodes.Status200OK, catalog.Body)
                : new PersonalResponse(StatusCodes.Status412PreconditionFailed);
        }

        if (download.Kind == PersonalDownloadKind.Routes)
        {
            if (file.Routes is not { } routes || routes.Revision != download.Revision)
            {
                return new PersonalResponse(StatusCodes.Status412PreconditionFailed);
            }
            var json = JsonSerializer.Serialize(routes, FederationProtocol.Json);
            return new PersonalResponse(StatusCodes.Status200OK, json);
        }

        var revision = SubscriptionAnswer.ConfigRevision(file.Body);
        return revision == download.Revision
            ? new PersonalResponse(StatusCodes.Status200OK, file.Body)
            : new PersonalResponse(StatusCodes.Status412PreconditionFailed);
    }

    /// <summary>
    /// Собирает элементы и явные отзывы одного устройства.
    /// </summary>
    internal async Task<PersonalManifest> BuildAsync(
        PersonalPublisher publisher,
        string signingKey,
        Guid subscription,
        Guid device,
        string state,
        string title,
        CancellationToken ct)
    {
        var items = new List<PersonalItem>();
        var revoked = new List<PersonalRevocation>();
        var choice = publisher.Protocol;
        var profiles = await _db.PersonalProfiles.AsNoTracking()
            .Where(p => p.DeviceId == device && (choice == null || p.Protocol == choice))
            .OrderBy(p => p.Priority == null).ThenBy(p => p.Priority).ThenBy(p => p.Id)
            .ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var profile in profiles)
        {
            if (!profile.Allowed || state is "blocked" or "revoked")
            {
                var withdrawal = new PersonalRevocation(profile.Id, profile.Generation);
                revoked.Add(withdrawal);
                continue;
            }

            if (profile.Retiring || profile.WithdrawnThrough.HasValue)
            {
                var previous = profile.Retiring ? checked(profile.Generation - 1) : profile.WithdrawnThrough!.Value;
                var withdrawal = new PersonalRevocation(profile.Id, previous);
                revoked.Add(withdrawal);
            }

            if (state != "allowed")
            {
                continue;
            }

            var file = await FileAsync(publisher, profile, ct).ConfigureAwait(false);
            var protocol = profile.Protocol == AccessProtocol.Awg ? "awg" : "xray";
            var status = file is null ? "pending" : "ready";
            var revision = file is null ? null : SubscriptionAnswer.ConfigRevision(file.Body);
            var query = PersonalSelection.Query(publisher.Protocol);
            var url = revision is null ? null : string.Create(CultureInfo.InvariantCulture,
                $"{publisher.Root}/{profile.Id:D}/{profile.Generation}/{revision}?{query}");
            var routes = PersonalRouteDelivery.Manifest(file?.Routes);
            var legacy = file is null ? null : profile.LegacyMember;
            var display = file is null ? null : profile.Name ?? file.Name;
            var profileId = profile.Id.ToString("D");
            var settings = file is null ? null : PublishedSettings.For(publisher.Server, profileId, protocol, profile.ClientSettingsJson);
            var item = new PersonalItem(
                profile.Id,
                profile.ServerId,
                protocol,
                profile.Generation,
                items.Count,
                profile.Priority,
                status,
                display,
                revision,
                url,
                legacy,
                routes,
                settings);
            items.Add(item);
        }

        var mirrors = state == "allowed" ? publisher.Mirrors : [];
        var catalog = items.Any(item => item.State == "ready")
            ? await _catalog.AnnounceAsync(device, publisher.Template, ct).ConfigureAwait(false)
            : null;
        return new PersonalManifest(
            PersonalManifest.Usage,
            2,
            publisher.Server,
            signingKey,
            subscription,
            device,
            0,
            state,
            title,
            mirrors,
            items,
            revoked)
        {
            RoutingCatalog = catalog,
            Protocol = PersonalSelection.Code(publisher.Protocol),
        };
    }

    private async Task<PersonalFile?> FileAsync(
        PersonalPublisher publisher,
        PersonalProfileEntity profile,
        CancellationToken ct)
    {
        var file = await ReadFileAsync(publisher, profile, ct).ConfigureAwait(false);
        if (file is null)
        {
            return null;
        }
        try
        {
            return await _delivery.ApplyAsync(publisher, profile, file, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException or EndOfStreamException)
        {
            _logger.LogWarning(ex, "Invalid route data for personal profile {ProfileId}", profile.Id);
            return null;
        }
    }

    private async Task<PersonalFile?> ReadFileAsync(
        PersonalPublisher publisher,
        PersonalProfileEntity profile,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!profile.Allowed || profile.Retiring || !profile.Provisioned
            || profile.PendingAction != AssignmentAction.Keep || profile.BindingId is null)
        {
            return null;
        }

        if (profile.ServerId != publisher.Server)
        {
            return publisher.Remote is { } files
                ? await files.ReadAsync(profile, ct).ConfigureAwait(false)
                : null;
        }

        var source = profile.Protocol switch
        {
            AccessProtocol.Awg => _awg,
            AccessProtocol.Xray => _xray,
            _ => throw new InvalidOperationException("Unknown profile protocol."),
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await source.ReadAsync(profile, publisher.Host, budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && (ex is IOException or TimeoutException || ex is OperationCanceledException && budget.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Personal profile {ProfileId} is unavailable", profile.Id);
            return null;
        }
    }
}
