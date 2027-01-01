using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class PersonalHappFeed : IPersonalHappSource
{
    private static readonly PersonalHappResponse Missing = new(StatusCodes.Status404NotFound);
    private readonly AppDbContext _db;
    private readonly PersonalHappInvitations _tickets;
    private readonly PersonalDeviceRegistry _devices;
    private readonly PersonalOwnerRegistry _owners;
    private readonly PersonalAccessManager _manager;
    private readonly PersonalSubscriptionLinks _links;
    private readonly PersonalPublication _publication;
    private readonly FederationStore _servers;
    private readonly ProfileAdmission _admission;
    private readonly IHappRoutingSource _routing;
    private readonly DelegatedFiles? _remote;
    private readonly PanelStore _panels;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalHappFeed(
        AppDbContext db,
        PersonalHappInvitations tickets,
        PersonalDeviceRegistry devices,
        PersonalOwnerRegistry owners,
        PersonalAccessManager manager,
        PersonalSubscriptionLinks links,
        PersonalPublication publication,
        FederationStore servers,
        ProfileAdmission admission,
        IHappRoutingSource routing,
        PanelStore panels,
        DelegatedFiles? remote = null)
    {
        _db = db;
        _tickets = tickets;
        _devices = devices;
        _owners = owners;
        _manager = manager;
        _links = links;
        _publication = publication;
        _servers = servers;
        _admission = admission;
        _routing = routing;
        _remote = remote;
        _panels = panels;
    }

    public async Task<PersonalHappResponse> ReadAsync(
        PersonalHappRequest request,
        SubscriptionSettings settings,
        CancellationToken ct)
    {
        var host = request.Origin.IdnHost;
        if (!_links.Current(settings) || settings.Domains.Count > 0
            && !settings.Domains.Contains(host, StringComparer.OrdinalIgnoreCase)
            || _tickets.Read(request.Ticket, request.Subscription) is not { } grant)
        {
            return Missing;
        }

        var access = await _devices.RequestHappAsync(grant, request.Activate, ct).ConfigureAwait(false);
        if (access.Status is not AdmissionStatus.Allowed || access.OwnerId is not { } ownerId || access.DeviceId is not { } deviceId)
        {
            return Missing;
        }

        if (access.BoundNow)
        {
            await _manager.ReconcileAsync(ownerId, ct).ConfigureAwait(false);
        }

        var owner = await _owners.FindAsync(ownerId, ct).ConfigureAwait(false);
        if (owner is not { Enabled: true, Published: true } || owner.SubscriptionId != request.Subscription)
        {
            return Missing;
        }

        var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var remote = _remote is null ? null : await _remote.FetchHappAsync(deviceId, ct).ConfigureAwait(false);
        var templates = new TemplateStore(_db);
        var template = await templates.EffectiveAsync(owner.TemplateId, ct).ConfigureAwait(false);
        var publisher = _links.Publisher(settings, local, owner.SubscriptionId, host, includeMirrors: false)
            with { Template = template, Remote = remote, OnDemand = owner.RoutesOnDemand };
        var parts = await _publication.ReadHappAsync(publisher, deviceId, request.Hardware, request.Activate, _admission, ct)
            .ConfigureAwait(false);
        if (parts.Links.Count == 0)
        {
            var status = parts.Error == "access-unavailable" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound;
            return new PersonalHappResponse(status, Error: parts.Error);
        }

        var scope = $"personal/{request.Subscription:D}/{deviceId:D}";
        var routing = await _routing.ReadAsync(parts.Routing, parts.Members, scope, request.Origin, ct).ConfigureAwait(false);
        var latest = await _devices.RequestHappAsync(grant, activate: false, ct).ConfigureAwait(false);
        if (!_links.Current(settings) || latest.Status != AdmissionStatus.Allowed)
        {
            return Missing;
        }

        var panel = await _panels.ReadAsync(ct).ConfigureAwait(false);
        var title = owner.Title(panel, publisher.Host);
        return new PersonalHappResponse(StatusCodes.Status200OK, parts.Links, routing, title);
    }
}
