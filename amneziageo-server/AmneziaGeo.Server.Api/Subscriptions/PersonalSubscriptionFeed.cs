using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class PersonalSubscriptionFeed : IPersonalSubscriptionSource
{
    private static readonly PersonalResponse Missing = new(StatusCodes.Status404NotFound);
    private readonly AppDbContext _db;
    private readonly PersonalDeviceRegistry _devices;
    private readonly PersonalAccessManager _manager;
    private readonly PersonalOwnerRegistry _owners;
    private readonly FederationStore _servers;
    private readonly PanelStore _panels;
    private readonly PersonalPublication _publication;
    private readonly PersonalSubscriptionLinks _links;
    private readonly DelegatedFiles? _remote;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalSubscriptionFeed(
        AppDbContext db,
        PersonalDeviceRegistry devices,
        PersonalAccessManager manager,
        PersonalOwnerRegistry owners,
        FederationStore servers,
        PanelStore panels,
        PersonalPublication publication,
        PersonalSubscriptionLinks links,
        DelegatedFiles? remote = null,
        TimeProvider? clock = null)
    {
        _db = db;
        _devices = devices;
        _manager = manager;
        _owners = owners;
        _servers = servers;
        _panels = panels;
        _publication = publication;
        _links = links;
        _remote = remote;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<PersonalResponse> ReadAsync(
        PersonalRequest request,
        SubscriptionSettings settings,
        CancellationToken ct)
    {
        if (!_links.Current(settings) || settings.Domains.Count > 0
            && !settings.Domains.Contains(request.Host, StringComparer.OrdinalIgnoreCase))
        {
            return Missing;
        }

        var files = request.Usage || _remote is null ? null : await _remote.FetchAsync(request, ct).ConfigureAwait(false);
        var (response, activation) = await _db.AloneAsync(ReadAuthorizedAsync, ct).ConfigureAwait(false);
        if (activation is { } ownerId)
        {
            await _manager.ReconcileAsync(ownerId, ct).ConfigureAwait(false);
            var refresh = request with { Name = null };
            return await ReadAsync(refresh, settings, ct).ConfigureAwait(false);
        }

        return _links.Current(settings) ? response : Missing;

        async Task<(PersonalResponse, Guid?)> ReadAuthorizedAsync()
        {
            var access = await _devices.RequestAsync(
                request.Token,
                request.Hardware,
                request.Installation,
                request.Name,
                ct,
                request.Subscription,
                lookupOnly: request.Usage).ConfigureAwait(false);
            var result = await ReadSnapshotAsync(request, access, settings, files, ct).ConfigureAwait(false);
            return (result, access.BoundNow ? access.OwnerId : null);
        }
    }

    private async Task<PersonalResponse> ReadSnapshotAsync(
        PersonalRequest request,
        PersonalAdmission access,
        SubscriptionSettings settings,
        DelegatedFiles.Snapshot? files,
        CancellationToken ct)
    {
        if (request.Usage && access.Status != AdmissionStatus.Allowed)
        {
            return Missing;
        }

        if (access.DeviceId is not { } deviceId || access.OwnerId is not { } ownerId
            || request.Download is not null && access.Status != AdmissionStatus.Allowed)
        {
            return Missing;
        }

        var owner = await _owners.FindAsync(ownerId, ct).ConfigureAwait(false);
        if (owner is null || owner.SubscriptionId != request.Subscription)
        {
            return Missing;
        }

        var identity = await _servers.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        if (request.Usage)
        {
            var installed = await _db.PersonalDevices.AsNoTracking().SingleAsync(
                d => d.Id == deviceId && d.OwnerId == ownerId, ct).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            return await PersonalUsage.ReadAsync(_db, identity, owner.SubscriptionId, installed, now, ct)
                .ConfigureAwait(false);
        }

        var includeMirrors = request.Download is null && access.Status == AdmissionStatus.Allowed;
        var publisher = _links.Publisher(settings, identity.ServerId, owner.SubscriptionId, request.Host, includeMirrors);
        var templates = new TemplateStore(_db, _clock);
        var template = await templates.EffectiveAsync(owner.TemplateId, ct).ConfigureAwait(false);
        publisher = publisher with { Remote = files, Template = template, OnDemand = owner.RoutesOnDemand };
        if (request.Download is { } download)
        {
            return await _publication.DownloadAsync(publisher, deviceId, download, ct).ConfigureAwait(false);
        }

        var device = await _db.PersonalDevices.SingleAsync(d => d.Id == deviceId && d.OwnerId == ownerId, ct)
            .ConfigureAwait(false);
        var publicKey = FederationSignatures.PublicKey(identity);
        var state = access.Status.ToString().ToLowerInvariant();
        var panel = await _panels.ReadAsync(ct).ConfigureAwait(false);
        var title = access.Status == AdmissionStatus.Allowed ? owner.Title(panel, publisher.Host) : string.Empty;
        var manifest = await _publication.BuildAsync(
            publisher,
            publicKey,
            owner.SubscriptionId,
            deviceId,
            state,
            title,
            ct).ConfigureAwait(false);
        var body = manifest.Publish(identity, device);
        var result = request.Confirmation is { } confirmation
            ? Confirm(device, manifest, body, confirmation)
            : new PersonalResponse(StatusCodes.Status200OK, body);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _db.Entry(device).State = EntityState.Detached;
        return result;
    }

    private static PersonalResponse Confirm(
        PersonalDeviceEntity device,
        PersonalManifest manifest,
        string body,
        PersonalConfirmation confirmation)
    {
        if (confirmation.Version != device.PublishedRevision || confirmation.ETag != SubscriptionAnswer.Revision(body))
        {
            return new PersonalResponse(StatusCodes.Status412PreconditionFailed);
        }

        if (manifest.State is "pending" or "unpublished" || manifest.Items.Any(item => item.State != "ready"))
        {
            return new PersonalResponse(StatusCodes.Status409Conflict);
        }

        device.AppliedRevision = confirmation.Version;
        return new PersonalResponse(StatusCodes.Status204NoContent);
    }
}
