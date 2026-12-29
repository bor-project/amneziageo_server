using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PanelPlan(
    PanelPreview Preview,
    AssignmentSignals Signals,
    PersonalTemplatePreview? Template = null,
    PanelOwner? Owner = null,
    PersonalChange? Device = null,
    InterfaceSelection[]? AdoptedPriorities = null);

internal sealed class PersonalPanelPlanner
{
    private readonly PersonalPanelReader _reader;
    private readonly PersonalAssignmentStore _store;
    private readonly IPersonalComposition _composition;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalPanelPlanner(
        PersonalPanelReader reader,
        PersonalAssignmentStore store,
        IPersonalComposition composition)
    {
        _reader = reader;
        _store = store;
        _composition = composition;
    }

    internal async Task<PanelPlan> PlanAsync(PanelDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft.Stamp);
        if (draft.AdoptedPriorities is not null && draft.Kind != "owner")
        {
            throw new ArgumentException("Only client edits can set assigned profile priorities.");
        }
        var snapshot = await _reader.ReadAsync(string.Empty, ct).ConfigureAwait(false);
        var state = snapshot.State;
        if (draft.Kind == "template")
        {
            return await TemplateAsync(snapshot, draft, ct).ConfigureAwait(false);
        }

        if (draft.OwnerId is not { } id || id == Guid.Empty)
        {
            throw new ArgumentException("Missing owner.");
        }

        var owner = state.Owners.SingleOrDefault(item => item.Id == id);
        if (owner is null && (draft.Kind == "device" || draft.Stamp.Length != 0))
        {
            throw PanelFault.Missing();
        }

        if (owner is not null && draft.Stamp != owner.Stamp)
        {
            throw PanelFault.Changed();
        }

        return draft.Kind switch
        {
            "owner" => Owner(snapshot, draft, id, owner),
            "device" when owner is not null => Device(snapshot, draft, owner),
            _ => throw new ArgumentException("Unknown change."),
        };
    }

    private async Task<PanelPlan> TemplateAsync(
        PanelSnapshot snapshot,
        PanelDraft draft,
        CancellationToken ct)
    {
        var template = FindTemplate(snapshot.State, draft.TemplateId);
        if (template.Stamp != draft.Stamp)
        {
            throw PanelFault.Changed();
        }

        var selected = Validate(draft.Selection);
        CheckAvailable(snapshot.State, selected, template.Selection);
        var selection = selected.Select(item => item.Selection()).ToArray();
        var preview = await _store.PreviewAsync(template.Id, selection, snapshot.Signals, ct).ConfigureAwait(false);
        var affected = snapshot.State.Owners.Where(row => row.TemplateId == template.Id).ToArray();
        var plans = preview.Profiles.Select(row => row.Plan).ToArray();
        var result = Describe(snapshot, draft, affected, plans, selected);
        return new PanelPlan(result, snapshot.Signals, Template: preview);
    }

    private PanelPlan Owner(
        PanelSnapshot snapshot,
        PanelDraft draft,
        Guid id,
        PanelOwner? owner)
    {
        var name = draft.Name?.Trim();
        if (name is not { Length: > 0 and <= 128 } || name.Any(char.IsControl)
            || draft.DeviceLimit is not { } limit || limit < 0
            || draft.Enabled is not { } enabled || draft.Published is not { } published)
        {
            throw new ArgumentException("Invalid owner.");
        }

        var state = snapshot.State;
        if (!string.Equals(owner?.Name, name, StringComparison.OrdinalIgnoreCase)
            && state.Owners.Any(row => row.Id != id && string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw PanelFault.Duplicate();
        }

        var template = FindTemplate(state, draft.TemplateId);
        var included = Validate(draft.Included);
        var excluded = Validate(draft.Excluded);
        var targets = included.Select(item => item.Target()).ToHashSet();
        var known = state.Interfaces.Select(item => item.Target()).ToHashSet();
        foreach (var item in excluded)
        {
            var target = item.Target();
            if (targets.Contains(target) || !known.Contains(target))
            {
                throw new ArgumentException("Invalid exclusion.");
            }
        }

        var effective = _reader.Resolve(template.Selection, included, excluded);
        var previous = owner?.Effective ?? [];
        CheckAvailable(state, effective, previous);
        var members = owner?.Devices ?? [];
        if (limit > 0 && members.Count(row => row.Allowed && !row.Revoked) > limit)
        {
            throw PanelFault.Limit();
        }

        var changed = owner is not null && owner.TemplateId != template.Id;
        var onDemand = draft.RoutesOnDemand ?? owner?.RoutesOnDemand ?? false;
        var next = new PanelOwner(
            id, name, template.Id, draft.Stamp, limit, enabled, published,
            string.Empty, included, excluded, effective, members, onDemand);
        var adopted = draft.AdoptedPriorities is null
            ? null
            : Validate(draft.AdoptedPriorities).Select(item => item.Selection()).ToArray();
        var plans = Calculate(next, snapshot.Signals, changed, adopted);
        var source = owner ?? next;
        var result = Describe(snapshot, draft, [source], plans, effective);
        return new PanelPlan(result, snapshot.Signals, Owner: next, AdoptedPriorities: adopted);
    }

    private PanelPlan Device(PanelSnapshot snapshot, PanelDraft draft, PanelOwner owner)
    {
        var member = owner.Devices.SingleOrDefault(row => row.Id == draft.DeviceId)
            ?? throw PanelFault.Missing();
        if (draft.Allowed is not { } allowed)
        {
            throw new ArgumentException("Missing device decision.");
        }

        if (allowed)
        {
            if (!owner.Enabled || !member.Bound && !member.Invitable)
            {
                throw PanelFault.Blocked();
            }

            var used = owner.Devices.Count(row => row.Allowed && !row.Revoked && row.Id != member.Id);
            if (owner.DeviceLimit > 0 && used >= owner.DeviceLimit)
            {
                throw PanelFault.Limit();
            }
        }

        var update = member with { Allowed = allowed, Revoked = !allowed };
        var devices = owner.Devices.Select(row => row.Id == member.Id ? update : row).ToArray();
        var next = owner with { Devices = devices };
        var plans = Calculate(next, snapshot.Signals, false);
        var change = new PersonalChange(owner.Id, AccessChange.Device, allowed, member.Id);
        var result = Describe(snapshot, draft, [owner], plans, owner.Effective);
        return new PanelPlan(result, snapshot.Signals, Device: change);
    }

    private IReadOnlyList<AssignmentPlan> Calculate(
        PanelOwner owner,
        AssignmentSignals signals,
        bool templateChanged,
        InterfaceSelection[]? adoptedPriorities = null)
    {
        var devices = new List<AccessDevice>();
        var current = new List<CurrentAssignment>();
        foreach (var member in owner.Devices)
        {
            var allowed = member.Allowed && !member.Revoked;
            var device = new AccessDevice(member.Id, allowed) { Prepared = !member.Bound && member.Invitable };
            devices.Add(device);
            foreach (var entry in member.Profiles)
            {
                var action = Enum.Parse<AssignmentAction>(entry.Action, true);
                var target = entry.Target();
                var assignment = new CurrentAssignment(
                    member.Id, target, entry.Priority, entry.Active, entry.Provisioned, entry.Allowed, action)
                {
                    Adopted = entry.Adopted,
                };
                current.Add(assignment);
            }
        }

        var selection = owner.Effective.Select(row => row.Selection()).ToArray();
        var request = new CompositionRequest(
            owner.Id, owner.Enabled, devices, selection, [], [], current, signals.OfflineServers)
        {
            TemplateChanged = templateChanged,
            AdoptedPriorities = adoptedPriorities,
        };
        return _composition.Plan(request);
    }

    private static PanelPreview Describe(
        PanelSnapshot snapshot,
        PanelDraft draft,
        PanelOwner[] owners,
        IReadOnlyList<AssignmentPlan> plans,
        IReadOnlyList<PanelSelection> effective)
    {
        var available = snapshot.State.Interfaces.Where(item => item.Available)
            .Select(item => item.Target()).ToHashSet();
        var existing = owners.SelectMany(owner => owner.Devices)
            .SelectMany(device => device.Profiles, (device, profile) => new { device.Id, profile })
            .ToDictionary(item => (item.Id, item.profile.Target()), item => item.profile);
        var changes = new List<PanelChange>();
        foreach (var plan in plans)
        {
            if (plan.Action == AssignmentAction.Keep)
            {
                continue;
            }

            var protocol = PanelTarget.Code(plan.Target.Protocol);
            var action = plan.Action.ToString().ToLowerInvariant();
            var key = (plan.DeviceId, plan.Target);
            if (existing.TryGetValue(key, out var current) && current.Action == action
                && current.Allowed == plan.Allowed && current.Priority == plan.Priority)
            {
                continue;
            }

            var queued = plan.Queued || plan.Action != AssignmentAction.Revoke && !available.Contains(plan.Target);
            var entry = new PanelChange(
                plan.Target.ServerId, protocol, plan.Target.InterfaceId, plan.Priority,
                plan.OwnerId, plan.DeviceId, action, plan.Active, queued);
            changes.Add(entry);
        }

        var relevant = effective.Select(item => item.Target()).ToHashSet();
        relevant.UnionWith(plans.Select(plan => plan.Target));
        var active = snapshot.State.Interfaces.Where(item => relevant.Contains(item.Target())).ToArray();
        var names = owners.Select(owner =>
        {
            var members = owner.Devices.Select(member => new PanelReviewDevice(member.Id, member.Name)).ToArray();
            return new PanelReviewOwner(owner.Id, owner.Name, members);
        }).ToArray();
        var templateName = draft.Kind == "device" ? string.Empty : FindTemplate(snapshot.State, draft.TemplateId).Name;
        var fingerprint = new
        {
            input = draft with { Confirmation = null },
            names,
            templateName,
            owners = owners.Select(owner => new
            {
                owner.Id,
                owner.Stamp,
                devices = owner.Devices.Select(d => new { d.Id, d.Allowed, d.Revoked, d.Bound, d.Invitable, d.Profiles }),
            }),
            active,
            effective,
            changes,
        };
        var confirmation = PanelRevision.Of(fingerprint);
        var count = draft.Kind == "device"
            ? changes.Select(item => item.DeviceId).Append(draft.DeviceId!.Value).Distinct().Count()
            : owners.Sum(row => row.Devices.Count);
        return new PanelPreview(confirmation, owners.Length, count, changes, effective, active, names, templateName);
    }

    private static PanelTemplate FindTemplate(PersonalPanelState state, long? id) =>
        state.Templates.SingleOrDefault(item => item.Id == id)
            ?? throw new ArgumentException("Unknown template.");

    private static T[] Validate<T>(T[]? entries) where T : PanelTarget
    {
        ArgumentNullException.ThrowIfNull(entries);
        var seen = new HashSet<AccessInterface>();
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            var target = entry.Target();
            if (!seen.Add(target))
            {
                throw new ArgumentException("Duplicate selection.");
            }
        }

        return entries;
    }

    private static void CheckAvailable(
        PersonalPanelState state,
        IReadOnlyList<PanelSelection> selection,
        IReadOnlyList<PanelSelection> previous)
    {
        var retained = previous.Select(item => item.Target()).ToHashSet();
        var available = state.Interfaces.Where(item => item.Available).Select(item => item.Target()).ToHashSet();
        foreach (var entry in selection)
        {
            var target = entry.Target();
            if (!available.Contains(target) && !retained.Contains(target))
            {
                throw new ArgumentException("Unavailable interface.");
            }
        }
    }
}
