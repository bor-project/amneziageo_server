using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class PersonalPanelEditor
{
    private readonly AppDbContext _db;
    private readonly PersonalOwnerRegistry _registry;
    private readonly PersonalPanelPlanner _planner;
    private readonly PersonalAccessPolicy _policy;
    private readonly PersonalAssignmentStore _store;
    private readonly PersonalAccessManager _manager;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalPanelEditor(
        AppDbContext db,
        PersonalOwnerRegistry registry,
        PersonalPanelPlanner planner,
        PersonalAccessPolicy policy,
        PersonalAssignmentStore store,
        PersonalAccessManager manager)
    {
        _db = db;
        _registry = registry;
        _planner = planner;
        _policy = policy;
        _store = store;
        _manager = manager;
    }

    internal Task<PanelPreview> PreviewAsync(PanelDraft draft, CancellationToken ct) =>
        _db.AloneAsync(async () =>
        {
            var plan = await PlanAsync(draft, ct).ConfigureAwait(false);
            return plan.Preview;
        }, ct);

    internal Task ApplyAsync(PanelDraft draft, CancellationToken ct) =>
        _manager.ApplyBatchAsync(
            token => _db.AloneAsync(() => SaveAsync(draft, token), token), ct);

    private async Task<PanelPlan> PlanAsync(PanelDraft draft, CancellationToken ct)
    {
        var plan = await _planner.PlanAsync(draft, ct).ConfigureAwait(false);
        if (plan.Device is null)
        {
            var template = ProfileAdmissionRules.Template(_db, draft.TemplateId);
            var restricted = await template.AnyAsync(row => row.BindDevice == true || row.AmneziaGeoOnly == true, ct)
                .ConfigureAwait(false);
            if (restricted)
            {
                var server = await ProfileAdmissionEntity.LocalServers(_db).SingleOrDefaultAsync(ct).ConfigureAwait(false);
                if (plan.Preview.Effective.Any(item => item.ServerId != server))
                {
                    throw PanelFault.RemoteAdmission();
                }

                if (plan.Owner is { } next)
                {
                    var moving = _db.PersonalOwners.Where(row => row.Id == next.Id && row.TemplateId != next.TemplateId);
                    await AdmissionTarget.RequireRemoteReleaseAsync(_db, moving, ct).ConfigureAwait(false);
                }
            }
        }

        return plan;
    }

    private async Task<Guid[]> SaveAsync(PanelDraft draft, CancellationToken ct)
    {
        var plan = await PlanAsync(draft, ct).ConfigureAwait(false);
        if (draft.Confirmation != plan.Preview.Confirmation)
        {
            throw PanelFault.Stale();
        }

        var changed = plan.Preview.Changes.Select(item => item.DeviceId).ToHashSet();
        if (plan.Template is { } template)
        {
            await _store.ApplyTemplateAsync(template, plan.Signals, ct).ConfigureAwait(false);
        }
        else if (plan.Owner is { } owner)
        {
            await SaveOwnerAsync(owner, plan, changed, ct).ConfigureAwait(false);
        }
        else if (plan.Device is { } decision)
        {
            var outcome = await _policy.ApplyAsync(decision, ct).ConfigureAwait(false);
            if (outcome != AccessOutcome.Accepted)
            {
                throw PanelFault.From(outcome);
            }

            changed.Add(decision.DeviceId!.Value);
        }

        if (changed.Count > 0)
        {
            await _db.PersonalDevices.Where(device => changed.Contains(device.Id))
                .ExecuteUpdateAsync(update => update.SetProperty(device => device.PublishedHash, (string?)null), ct)
                .ConfigureAwait(false);
        }

        return plan.Preview.Changes.Select(item => item.OwnerId).Distinct().ToArray();
    }

    private async Task SaveOwnerAsync(
        PanelOwner next,
        PanelPlan plan,
        HashSet<Guid> changed,
        CancellationToken ct)
    {
        var creating = next.Stamp.Length == 0;
        if (creating)
        {
            var draft = new PersonalOwnerDraft(next.Id, next.Name, next.TemplateId, next.DeviceLimit, next.Published);
            await _registry.RegisterAsync(draft, ct).ConfigureAwait(false);
        }

        var owner = await _db.PersonalOwners.SingleAsync(row => row.Id == next.Id, ct).ConfigureAwait(false);
        var subscription = await _db.PersonalSubscriptions.SingleAsync(row => row.OwnerId == next.Id, ct)
            .ConfigureAwait(false);
        var moved = owner.TemplateId != next.TemplateId;
        if (moved)
        {
            await ProfileAdmissionRules.MoveOwnerAsync(_db, owner.Id, next.TemplateId, ct).ConfigureAwait(false);
        }

        if (owner.Name != next.Name || owner.Enabled != next.Enabled || owner.RoutesOnDemand != next.RoutesOnDemand
            || subscription.Published != next.Published)
        {
            var devices = next.Devices.Select(device => device.Id);
            changed.UnionWith(devices);
        }

        owner.Name = next.Name;
        owner.TemplateId = next.TemplateId;
        owner.DeviceLimit = next.DeviceLimit;
        owner.RoutesOnDemand = next.RoutesOnDemand;
        owner.Enabled = next.Enabled;
        subscription.Published = next.Published;
        await ReplaceOverridesAsync(next, ct).ConfigureAwait(false);
        var reordered = plan.AdoptedPriorities is not null && changed.Count > 0;
        if (!creating && (reordered || _db.ChangeTracker.HasChanges()))
        {
            owner.Revision = checked(owner.Revision + 1);
        }

        await _store.ReconcileAsync(next.Id, plan.Signals, ct, moved, plan.AdoptedPriorities).ConfigureAwait(false);
    }

    private async Task ReplaceOverridesAsync(PanelOwner owner, CancellationToken ct)
    {
        var rows = await _db.PersonalOverrides.Where(row => row.OwnerId == owner.Id)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var existing = rows.ToDictionary(row => new AccessInterface(row.ServerId, row.Protocol, row.InterfaceId));
        foreach (var inclusion in owner.Included)
        {
            Set(inclusion, false, inclusion.Priority);
        }

        foreach (var exclusion in owner.Excluded)
        {
            Set(exclusion, true, null);
        }

        _db.PersonalOverrides.RemoveRange(existing.Values);

        void Set(
            PanelTarget item,
            bool excluded,
            int? priority)
        {
            var target = item.Target();
            if (!existing.Remove(target, out var row))
            {
                row = new PersonalOverrideEntity
                {
                    OwnerId = owner.Id,
                    ServerId = target.ServerId,
                    Protocol = target.Protocol,
                    InterfaceId = target.InterfaceId,
                };
                _db.PersonalOverrides.Add(row);
            }

            row.Excluded = excluded;
            row.Priority = priority;
        }
    }
}
