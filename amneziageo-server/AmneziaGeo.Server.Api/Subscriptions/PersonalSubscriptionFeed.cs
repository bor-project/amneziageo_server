using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record PersonalHelloTarget(AccessProtocol Protocol, string Interface, string Binding);

internal sealed record PersonalHelloRevision(string Revision, bool Routes, bool Presets);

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
        if (!Serves(request, settings))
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
            var (result, _) = await ReadSnapshotAsync(request, access, settings, files, ct).ConfigureAwait(false);
            return (result, access.BoundNow ? access.OwnerId : null);
        }
    }

    internal async Task<PersonalHelloRevision?> ReadHelloAsync(
        PersonalRequest request,
        SubscriptionSettings settings,
        PersonalHelloTarget target,
        CancellationToken ct)
    {
        if (!Serves(request, settings))
        {
            return null;
        }

        var snapshot = await _db.AloneAsync(ReadAuthorizedAsync, ct).ConfigureAwait(false);
        return _links.Current(settings) ? snapshot : null;

        async Task<PersonalHelloRevision?> ReadAuthorizedAsync()
        {
            var access = await _devices.RequestAsync(
                request.Token,
                request.Hardware,
                request.Installation,
                null,
                ct,
                request.Subscription,
                lookupOnly: true).ConfigureAwait(false);
            if (access.Status != AdmissionStatus.Allowed)
            {
                return null;
            }

            var (response, item) = await ReadSnapshotAsync(request, access, settings, null, ct, target)
                .ConfigureAwait(false);
            if (response.Body is not { } body || item is null)
            {
                return null;
            }

            var revision = SubscriptionAnswer.Revision(body);
            return new PersonalHelloRevision(revision, item.Routes, item.Presets);
        }
    }

    private bool Serves(PersonalRequest request, SubscriptionSettings settings) =>
        _links.Current(settings) && (settings.Domains.Count == 0
            || settings.Domains.Contains(request.Host, StringComparer.OrdinalIgnoreCase));

    private async Task<(PersonalResponse Response, HelloSections? Sections)> ReadSnapshotAsync(
        PersonalRequest request,
        PersonalAdmission access,
        SubscriptionSettings settings,
        DelegatedFiles.Snapshot? files,
        CancellationToken ct,
        PersonalHelloTarget? target = null)
    {
        if (request.Usage && access.Status != AdmissionStatus.Allowed)
        {
            return (Missing, null);
        }

        if (access.DeviceId is not { } deviceId || access.OwnerId is not { } ownerId
            || request.Download is not null && access.Status != AdmissionStatus.Allowed)
        {
            return (Missing, null);
        }

        var owner = await _owners.FindAsync(ownerId, ct).ConfigureAwait(false);
        if (owner is null || owner.SubscriptionId != request.Subscription)
        {
            return (Missing, null);
        }

        var identity = await _servers.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        if (request.Usage)
        {
            var installed = await _db.PersonalDevices.AsNoTracking().SingleAsync(
                d => d.Id == deviceId && d.OwnerId == ownerId, ct).ConfigureAwait(false);
            var now = _clock.GetUtcNow();
            var usage = await PersonalUsage.ReadAsync(_db, identity, owner.SubscriptionId, installed, now, ct, request.Protocol)
                .ConfigureAwait(false);
            return (usage, null);
        }

        var targetId = default(Guid?);
        if (target is not null)
        {
            if (request.Protocol is { } selector && selector != target.Protocol)
            {
                return (Missing, null);
            }

            targetId = await FindHelloProfileAsync(deviceId, identity.ServerId, target, ct).ConfigureAwait(false);
            if (targetId is null)
            {
                return (Missing, null);
            }
        }

        var includeMirrors = request.Download is null && access.Status == AdmissionStatus.Allowed;
        var publisher = _links.Publisher(
            settings, identity.ServerId, owner.SubscriptionId, request.Host, includeMirrors, request.Protocol);
        var templates = new TemplateStore(_db, _clock);
        var template = await templates.EffectiveAsync(owner.TemplateId, ct).ConfigureAwait(false);
        publisher = publisher with { Remote = files, Template = template, OnDemand = owner.RoutesOnDemand };
        if (request.Download is { } download)
        {
            var file = await _publication.DownloadAsync(publisher, deviceId, download, ct).ConfigureAwait(false);
            return (file, null);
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
        var sections = default(HelloSections);
        if (targetId is { } profileId)
        {
            var item = manifest.Items.SingleOrDefault(item => item.Id == profileId && item.State == "ready");
            if (item is null)
            {
                _db.Entry(device).State = EntityState.Detached;
                return (Missing, null);
            }

            sections = new HelloSections(item.Routes is not null, manifest.RoutingCatalog is not null);
        }

        var previous = PersonalPublicationState.Read(device, manifest.Protocol);
        var (body, published) = manifest.Publish(identity, previous);
        var result = request.Confirmation is { } confirmation
            ? Confirm(published, manifest, body, confirmation)
            : new PersonalResponse(StatusCodes.Status200OK, body);
        if (result.Status == StatusCodes.Status204NoContent)
        {
            published = published with { Applied = published.Version };
        }

        published.Save(device, manifest.Protocol);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        _db.Entry(device).State = EntityState.Detached;
        return (result, sections);
    }

    private async Task<Guid?> FindHelloProfileAsync(
        Guid device,
        Guid issuer,
        PersonalHelloTarget target,
        CancellationToken ct)
    {
        var active = _db.PersonalProfiles.AsNoTracking().Where(row => row.DeviceId == device && row.Allowed
            && row.Provisioned && !row.Retiring && row.PendingAction == AssignmentAction.Keep);
        if (await active.AnyAsync(row => row.ServerId != issuer, ct).ConfigureAwait(false))
        {
            return null;
        }

        return await active.Where(row => row.ServerId == issuer && row.Protocol == target.Protocol
                && row.InterfaceId == target.Interface && row.BindingId == target.Binding)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    private sealed record HelloSections(bool Routes, bool Presets);

    private static PersonalResponse Confirm(
        PersonalPublicationState state,
        PersonalManifest manifest,
        string body,
        PersonalConfirmation confirmation)
    {
        if (confirmation.Version != state.Version || confirmation.ETag != SubscriptionAnswer.Revision(body))
        {
            return new PersonalResponse(StatusCodes.Status412PreconditionFailed);
        }

        if (manifest.State is "pending" or "unpublished" || manifest.Items.Any(item => item.State != "ready"))
        {
            return new PersonalResponse(StatusCodes.Status409Conflict);
        }

        return new PersonalResponse(StatusCodes.Status204NoContent);
    }
}
