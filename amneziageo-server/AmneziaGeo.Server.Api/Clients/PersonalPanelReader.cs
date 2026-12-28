using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PanelSnapshot(
    PersonalPanelState State,
    AssignmentSignals Signals,
    IReadOnlySet<Guid> UnboundDevices);

internal sealed class PersonalPanelReader
{
    private readonly AppDbContext _db;
    private readonly IPersonalComposition _composition;
    private readonly PersonalPanelCatalog _catalog;
    private readonly PanelStore _panel;
    private readonly SubscriptionState _subscriptions;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalPanelReader(
        AppDbContext db,
        IPersonalComposition composition,
        PersonalPanelCatalog catalog,
        PanelStore panel,
        SubscriptionState subscriptions)
    {
        _db = db;
        _composition = composition;
        _catalog = catalog;
        _panel = panel;
        _subscriptions = subscriptions;
    }

    internal Task<PersonalPanelState> ListAsync(string host, CancellationToken ct) =>
        _db.AloneAsync(async () =>
        {
            var snapshot = await ReadAsync(host, ct).ConfigureAwait(false);
            return snapshot.State;
        }, ct);

    /// <summary>
    /// Собирает доступные для панели поля без реквизитов подключения.
    /// </summary>
    internal async Task<PanelSnapshot> ReadAsync(string host, CancellationToken ct)
    {
        var catalog = await _catalog.ReadAsync(ct).ConfigureAwait(false);
        var interfaces = catalog.Interfaces.ToDictionary(item => item.Target());
        var settings = await _panel.ReadAsync(ct).ConfigureAwait(false);
        var publisher = SubscriptionAnswer.Name(_subscriptions.Current, settings, host);
        var templates = await TemplatesAsync(ct).ConfigureAwait(false);
        var selections = templates.ToDictionary(t => t.Id ?? 0, t => t.Selection);
        var query =
            from owner in _db.PersonalOwners.AsNoTracking()
            join subscription in _db.PersonalSubscriptions on owner.Id equals subscription.OwnerId
            orderby owner.Name, owner.Id
            select new { owner.Id, owner.Name, owner.TemplateId, owner.DeviceLimit, owner.Enabled,
                owner.Revision, subscription.Published };
        var clients = await query.ToArrayAsync(ct).ConfigureAwait(false);
        var overrides = await _db.PersonalOverrides.AsNoTracking()
            .OrderBy(row => row.ServerId).ThenBy(row => row.Protocol).ThenBy(row => row.InterfaceId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var exceptions = overrides.ToLookup(row => row.OwnerId);
        var unbound = new HashSet<Guid>();
        var devices = await DevicesAsync(catalog, unbound, ct).ConfigureAwait(false);

        foreach (var template in templates)
        {
            CompleteCatalog(template.Selection);
        }

        var owners = new List<PanelOwner>();
        foreach (var client in clients)
        {
            var rows = exceptions[client.Id];
            var included = rows.Where(row => !row.Excluded).Select(Selection).ToArray();
            var excluded = rows.Where(row => row.Excluded).Select(Exclusion).ToArray();
            var members = devices[client.Id].ToArray();
            var entries = selections[client.TemplateId ?? 0];
            var effective = Resolve(entries, included, excluded);
            var fingerprint = new { client, included, excluded };
            var stamp = PanelRevision.Of(fingerprint);
            var title = SubscriptionName.Fill(settings.SubscriptionNameTemplate, publisher, client.Name, client.Id);
            var owner = new PanelOwner(
                client.Id,
                client.Name,
                client.TemplateId,
                stamp,
                client.DeviceLimit,
                client.Enabled,
                client.Published,
                title,
                included,
                excluded,
                effective,
                members);
            owners.Add(owner);
            CompleteCatalog(included);
            CompleteCatalog(excluded);
            foreach (var member in members)
            {
                CompleteCatalog(member.Profiles);
            }
        }

        var endpoints = interfaces.Values.ToArray();
        var state = new PersonalPanelState(endpoints, templates, owners);
        return new PanelSnapshot(state, catalog.Signals, unbound);

        void CompleteCatalog(IEnumerable<PanelTarget> targets)
        {
            foreach (var item in targets)
            {
                var target = item.Target();
                if (!interfaces.ContainsKey(target))
                {
                    var server = item.ServerId.ToString("D");
                    var local = catalog.LocalId == item.ServerId;
                    var missing = new PanelInterface(
                        item.ServerId,
                        server,
                        item.Protocol,
                        item.InterfaceId,
                        item.InterfaceId,
                        string.Empty,
                        false,
                        local);
                    interfaces.Add(target, missing);
                }
            }
        }
    }

    internal PanelSelection[] Resolve(
        IReadOnlyList<PanelSelection> template,
        IReadOnlyList<PanelSelection> included,
        IReadOnlyList<PanelTarget> excluded)
    {
        var selection = template.Select(item => item.Selection()).ToArray();
        var additions = included.Select(item => item.Selection()).ToArray();
        var removals = excluded.Select(item => item.Target()).ToArray();
        var effective = _composition.Resolve(selection, additions, removals);
        return effective.OrderBy(item => item.Priority is null).ThenBy(item => item.Priority)
            .ThenBy(item => item.Target.ServerId).ThenBy(item => item.Target.Protocol)
            .ThenBy(item => item.Target.InterfaceId, StringComparer.Ordinal).Select(PanelSelection.From).ToArray();
    }

    private async Task<PanelTemplate[]> TemplatesAsync(CancellationToken ct)
    {
        var rows = await _db.Templates.AsNoTracking().OrderBy(row => row.Name).ThenBy(row => row.Id)
            .Select(row => new { row.Id, row.Name }).ToArrayAsync(ct).ConfigureAwait(false);
        var targets = await _db.PersonalTemplateTargets.AsNoTracking()
            .OrderBy(row => row.Priority == null).ThenBy(row => row.Priority).ThenBy(row => row.Id)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var groups = targets.ToLookup(row => row.TemplateId);
        var fallback = Template(null, string.Empty);
        return rows.Select(row => Template(row.Id, row.Name)).Prepend(fallback).ToArray();

        PanelTemplate Template(long? id, string name)
        {
            var selection = groups[id].Select(row =>
            {
                var protocol = PanelTarget.Code(row.Protocol);
                return new PanelSelection(row.ServerId, protocol, row.InterfaceId, row.Priority);
            }).ToArray();
            var fingerprint = new { id, name, selection };
            var stamp = PanelRevision.Of(fingerprint);
            return new PanelTemplate(id, name, stamp, selection);
        }
    }

    private async Task<ILookup<Guid, PanelDevice>> DevicesAsync(
        PanelCatalog catalog,
        HashSet<Guid> unbound,
        CancellationToken ct)
    {
        var devices = await _db.PersonalDevices.AsNoTracking().OrderBy(row => row.Name).ThenBy(row => row.Id)
            .Select(row => new
            {
                row.OwnerId, row.Id, row.Name, row.Allowed, row.Revoked, row.LastSeenUtc,
                row.PublishedRevision, row.AppliedRevision,
                Waiting = row.PublishedHash == null,
                Unbound = row.InstallationHash == null,
            }).ToArrayAsync(ct).ConfigureAwait(false);
        var profiles = await _db.PersonalProfiles.AsNoTracking()
            .OrderBy(row => row.Priority == null).ThenBy(row => row.Priority).ThenBy(row => row.Id)
            .Select(row => new
            {
                row.DeviceId, row.ServerId, row.Protocol, row.InterfaceId, row.Priority, row.Id,
                row.Generation, row.PendingAction, row.Allowed, row.Provisioned, row.Retiring,
            }).ToArrayAsync(ct).ConfigureAwait(false);
        var available = catalog.Interfaces.Where(item => item.Available).Select(item => item.Target()).ToHashSet();
        var byDevice = profiles.ToLookup(row => row.DeviceId, row =>
        {
            var target = new AccessInterface(row.ServerId, row.Protocol, row.InterfaceId);
            var ready = available.Contains(target);
            var active = catalog.Signals.ActiveProfiles.Contains(row.Id);
            var protocol = PanelTarget.Code(row.Protocol);
            var action = row.PendingAction.ToString().ToLowerInvariant();
            return new PanelProfile(
                row.ServerId, protocol, row.InterfaceId, row.Priority, row.Id, row.Generation,
                action, row.Allowed, row.Provisioned, row.Retiring, ready, active);
        });
        return devices.ToLookup(row => row.OwnerId, row =>
        {
            if (row.Unbound)
            {
                unbound.Add(row.Id);
            }

            var seen = row.LastSeenUtc is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : default(DateTime?);
            var items = byDevice[row.Id].ToArray();
            return new PanelDevice(
                row.Id, row.Name, row.Allowed, row.Revoked, seen,
                row.PublishedRevision, row.AppliedRevision, row.Waiting, items);
        });
    }

    private static PanelSelection Selection(PersonalOverrideEntity row)
    {
        var protocol = PanelTarget.Code(row.Protocol);
        return new PanelSelection(row.ServerId, protocol, row.InterfaceId, row.Priority);
    }

    private static PanelTarget Exclusion(PersonalOverrideEntity row)
    {
        var protocol = PanelTarget.Code(row.Protocol);
        return new PanelTarget(row.ServerId, protocol, row.InterfaceId);
    }
}
