using System.Globalization;

namespace AmneziaGeo.Server.Core.PersonalSubscriptions;

public sealed class PersonalComposition : IPersonalComposition
{
    public void ValidateTemplate(IReadOnlyList<InterfaceSelection> selection)
    {
        var targets = IndexSelections(selection);
        ValidatePriorities(targets.Values);
    }

    public IReadOnlyList<AssignmentPlan> Plan(CompositionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.OfflineServers);
        if (request.OwnerId == Guid.Empty || request.OfflineServers.Contains(Guid.Empty))
        {
            throw new ArgumentException("Missing owner or server identity.");
        }

        var targets = Resolve(request.Template, request.Included, request.Excluded);
        var devices = IndexDevices(request.Devices);
        var remaining = IndexAssignments(request.Current);
        var prepared = request.Devices.Where(d => d.Prepared).Select(d => d.DeviceId).ToHashSet();
        var adopted = AdoptedPriorities(request, targets, CanRetain);
        var plans = new List<AssignmentPlan>();
        foreach (var (deviceId, allowed) in devices)
        {
            if (!request.Enabled || !allowed || prepared.Contains(deviceId))
            {
                continue;
            }

            foreach (var (target, priority) in targets)
            {
                var key = (deviceId, target);
                remaining.Remove(key, out var current);
                var action = ActionFor(current, priority, request.TemplateChanged);
                var plan = Describe(request, deviceId, target, priority, action, current);
                plans.Add(plan);
            }
        }

        foreach (var current in remaining.Values)
        {
            if (current.Adopted && CanRetain(current))
            {
                var priority = adopted.GetValueOrDefault(current.Target);
                var action = ActionFor(current, priority, request.TemplateChanged);
                var pinned = Describe(request, current.DeviceId, current.Target, priority, action, current);
                plans.Add(pinned);
            }
            else if (current.Allowed || current.Provisioned || current.PendingAction == AssignmentAction.Revoke)
            {
                var plan = Describe(request, current.DeviceId, current.Target, current.Priority, AssignmentAction.Revoke, current);
                plans.Add(plan);
            }
        }

        return plans.OrderBy(item => item.DeviceId)
            .ThenByDescending(item => item.Priority.HasValue)
            .ThenBy(item => item.Priority)
            .ThenBy(item => item.Target.ServerId)
            .ThenBy(item => item.Target.Protocol)
            .ThenBy(item => item.Target.InterfaceId, StringComparer.Ordinal)
            .ToArray();

        bool CanRetain(CurrentAssignment profile) =>
            request.Enabled && devices.GetValueOrDefault(profile.DeviceId)
            && (profile.Allowed && profile.Provisioned || !prepared.Contains(profile.DeviceId));
    }

    private static Dictionary<AccessInterface, int?> AdoptedPriorities(
        CompositionRequest request,
        IReadOnlyList<InterfaceSelection> targets,
        Func<CurrentAssignment, bool> canRetain)
    {
        var assigned = targets.ToDictionary(item => item.Target, item => item.Priority);
        var pinned = request.Current.Where(item => item.Adopted && !assigned.ContainsKey(item.Target));
        if (request.AdoptedPriorities is { } entries)
        {
            var ranks = IndexSelections(entries);
            var available = pinned.Select(item => item.Target).ToHashSet();
            if (ranks.Keys.Any(target => !available.Contains(target)))
            {
                throw new ArgumentException("Expected an independently assigned interface.");
            }

            var priorities = assigned.Values.Concat(ranks.Values);
            ValidatePriorities(priorities);
            foreach (var target in available)
            {
                assigned[target] = ranks.GetValueOrDefault(target);
            }
        }
        else
        {
            var occupied = assigned.Values.ToHashSet();
            var retained = pinned.Where(canRetain)
                .OrderByDescending(item => item.Allowed && item.Provisioned)
                .ThenByDescending(item => item.Allowed)
                .ThenBy(item => item.DeviceId);
            foreach (var profile in retained)
            {
                if (assigned.ContainsKey(profile.Target))
                {
                    continue;
                }

                assigned[profile.Target] = occupied.Add(profile.Priority) ? profile.Priority : null;
            }
        }

        return assigned;
    }

    private static AssignmentAction ActionFor(
        CurrentAssignment? current,
        int? priority,
        bool templateChanged)
    {
        if (current is not { Allowed: true, Provisioned: true })
        {
            return AssignmentAction.Create;
        }

        return current.Priority != priority || current.PendingAction == AssignmentAction.Update
            || templateChanged && current.Target.Protocol == AccessProtocol.Awg
            ? AssignmentAction.Update
            : AssignmentAction.Keep;
    }

    private static AssignmentPlan Describe(
        CompositionRequest request,
        Guid deviceId,
        AccessInterface target,
        int? priority,
        AssignmentAction action,
        CurrentAssignment? current)
    {
        var queued = action != AssignmentAction.Keep && request.OfflineServers.Contains(target.ServerId);
        var allowed = action != AssignmentAction.Revoke;
        var active = current?.Active ?? false;
        return new AssignmentPlan(request.OwnerId, deviceId, target, priority, action, queued, allowed, active);
    }

    public IReadOnlyList<InterfaceSelection> Resolve(
        IReadOnlyList<InterfaceSelection> template,
        IReadOnlyList<InterfaceSelection> included,
        IReadOnlyList<AccessInterface> excluded)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        var targets = IndexSelections(template);
        var additions = IndexSelections(included);
        foreach (var (target, priority) in additions)
        {
            targets[target] = priority;
        }

        foreach (var target in excluded)
        {
            ValidateTarget(target);
            targets.Remove(target);
        }

        ValidatePriorities(targets.Values);
        return targets.Select(item => new InterfaceSelection(item.Key, item.Value)).ToArray();
    }

    private static void ValidatePriorities(IEnumerable<int?> values)
    {
        var priorities = new HashSet<int>();
        foreach (var priority in values)
        {
            if (priority is { } rank && !priorities.Add(rank))
            {
                throw new ArgumentException("Duplicate priority in the effective selection.");
            }
        }
    }

    private static Dictionary<AccessInterface, int?> IndexSelections(IReadOnlyList<InterfaceSelection> selections)
    {
        ArgumentNullException.ThrowIfNull(selections);
        var targets = new Dictionary<AccessInterface, int?>();
        foreach (var item in selections)
        {
            ArgumentNullException.ThrowIfNull(item);
            ValidateTarget(item.Target);
            if (item.Priority is < 0 || !targets.TryAdd(item.Target, item.Priority) && targets[item.Target] != item.Priority)
            {
                throw new ArgumentException("Invalid or conflicting interface priority.");
            }
        }

        return targets;
    }

    private static Dictionary<Guid, bool> IndexDevices(IReadOnlyList<AccessDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var result = new Dictionary<Guid, bool>();
        foreach (var device in devices)
        {
            ArgumentNullException.ThrowIfNull(device);
            if (device.DeviceId == Guid.Empty
                || !result.TryAdd(device.DeviceId, device.Allowed) && result[device.DeviceId] != device.Allowed)
            {
                throw new ArgumentException("Invalid or conflicting device.");
            }
        }

        return result;
    }

    private static Dictionary<(Guid, AccessInterface), CurrentAssignment> IndexAssignments(
        IReadOnlyList<CurrentAssignment> assignments)
    {
        ArgumentNullException.ThrowIfNull(assignments);
        var result = new Dictionary<(Guid, AccessInterface), CurrentAssignment>();
        foreach (var item in assignments)
        {
            ArgumentNullException.ThrowIfNull(item);
            ValidateTarget(item.Target);
            var key = (item.DeviceId, item.Target);
            if (item.DeviceId == Guid.Empty || item.Priority is < 0 || !result.TryAdd(key, item) && result[key] != item)
            {
                throw new ArgumentException("Invalid or conflicting assignment.");
            }
        }

        return result;
    }

    private static void ValidateTarget(AccessInterface target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var id = target.InterfaceId;
        var valid = target.Protocol switch
        {
            AccessProtocol.Awg => long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && number > 0 && number.ToString(CultureInfo.InvariantCulture) == id,
            AccessProtocol.Xray => Guid.TryParseExact(id, "D", out var guid)
                && guid != Guid.Empty && guid.ToString("D") == id,
            _ => false,
        };
        if (target.ServerId == Guid.Empty || !valid)
        {
            throw new ArgumentException("Invalid server, protocol or interface identity.");
        }
    }
}
