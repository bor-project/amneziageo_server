using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed record AssignmentSignals(
    IReadOnlySet<Guid> OfflineServers,
    IReadOnlySet<Guid> ActiveProfiles);

public sealed record PlannedProfile(
    AssignmentPlan Plan,
    Guid? ProfileId,
    long Generation);

public sealed record PersonalTemplatePreview(
    long? TemplateId,
    IReadOnlyList<InterfaceSelection> Original,
    IReadOnlyList<InterfaceSelection> Selection,
    IReadOnlyList<PlannedProfile> Profiles);

public sealed class PersonalAssignmentStore
{
    private readonly AppDbContext _db;
    private readonly IPersonalComposition _composition;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAssignmentStore(
        AppDbContext db,
        IPersonalComposition composition)
    {
        _db = db;
        _composition = composition;
    }

    /// <summary>
    /// Рассчитывает изменения для владельцев шаблона.
    /// </summary>
    public async Task<PersonalTemplatePreview> PreviewAsync(
        long? templateId,
        IReadOnlyList<InterfaceSelection> selection,
        AssignmentSignals signals,
        CancellationToken ct)
    {
        _composition.ValidateTemplate(selection);
        if (_db.Database.CurrentTransaction is not null)
        {
            return await PreviewCoreAsync(templateId, selection, signals, ct).ConfigureAwait(false);
        }

        var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var preview = await PreviewCoreAsync(templateId, selection, signals, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return preview;
        }
    }

    private async Task<PersonalTemplatePreview> PreviewCoreAsync(
        long? templateId,
        IReadOnlyList<InterfaceSelection> selection,
        AssignmentSignals signals,
        CancellationToken ct)
    {
        await CheckTemplateAsync(templateId, ct).ConfigureAwait(false);
        var stored = await _db.PersonalTemplateTargets.AsNoTracking()
            .Where(item => item.TemplateId == templateId).ToArrayAsync(ct).ConfigureAwait(false);
        var original = stored.Select(Selection).ToArray();
        var draft = selection.Distinct().ToArray();
        var owners = _db.PersonalOwners.Where(owner => owner.TemplateId == templateId);
        var snapshot = await ReadAsync(owners, draft, signals, false, ct).ConfigureAwait(false);
        return new PersonalTemplatePreview(templateId, original, draft, snapshot.Plans);
    }

    private async Task CheckTemplateAsync(long? templateId, CancellationToken ct)
    {
        if (templateId is { } id && !await _db.Templates.AnyAsync(t => t.Id == id, ct).ConfigureAwait(false))
        {
            throw new ArgumentException("Unknown client template.");
        }
    }

    /// <summary>
    /// Применяет состав шаблона ко всем его владельцам.
    /// </summary>
    public async Task<IReadOnlyList<PlannedProfile>> ApplyTemplateAsync(
        PersonalTemplatePreview preview,
        AssignmentSignals signals,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var templateId = preview.TemplateId;
        var selection = preview.Selection;
        _composition.ValidateTemplate(selection);
        await PrepareAsync(ct).ConfigureAwait(false);
        await CheckTemplateAsync(templateId, ct).ConfigureAwait(false);
        var owners = _db.PersonalOwners.Where(owner => owner.TemplateId == templateId);
        var snapshot = await ReadAsync(owners, selection, signals, true, ct).ConfigureAwait(false);
        var stored = await _db.PersonalTemplateTargets.Where(item => item.TemplateId == templateId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var original = stored.Select(Selection).ToHashSet();
        if (!original.SetEquals(preview.Original) || !snapshot.Plans.SequenceEqual(preview.Profiles))
        {
            throw new DbUpdateConcurrencyException("Template preview is out of date.");
        }

        var remaining = selection.Distinct().ToDictionary(item => item.Target);
        foreach (var row in stored)
        {
            var target = Selection(row).Target;
            if (remaining.Remove(target, out var item))
            {
                row.Priority = item.Priority;
            }
            else
            {
                _db.PersonalTemplateTargets.Remove(row);
            }
        }

        foreach (var item in remaining.Values)
        {
            var row = new PersonalTemplateTargetEntity
            {
                TemplateId = templateId,
                ServerId = item.Target.ServerId,
                Protocol = item.Target.Protocol,
                InterfaceId = item.Target.InterfaceId,
                Priority = item.Priority,
            };
            _db.PersonalTemplateTargets.Add(row);
        }

        return await StoreAsync(snapshot, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Сохраняет назначения действующего шаблона в транзакции изменения доступа.
    /// </summary>
    public async Task<IReadOnlyList<PlannedProfile>> ReconcileAsync(
        Guid ownerId,
        AssignmentSignals signals,
        CancellationToken ct,
        bool templateChanged = false,
        IReadOnlyList<InterfaceSelection>? adoptedPriorities = null)
    {
        await PrepareAsync(ct).ConfigureAwait(false);
        var owners = _db.PersonalOwners.Where(owner => owner.Id == ownerId);
        var templateId = await owners.AsNoTracking().Select(owner => owner.TemplateId)
            .SingleAsync(ct).ConfigureAwait(false);
        var targets = await _db.PersonalTemplateTargets.AsNoTracking()
            .Where(item => item.TemplateId == templateId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var selection = targets.Select(Selection).ToArray();
        var snapshot = await ReadAsync(owners, selection, signals, true, ct, templateChanged, adoptedPriorities)
            .ConfigureAwait(false);
        return await StoreAsync(snapshot, ct, templateChanged).ConfigureAwait(false);
    }

    /// <summary>
    /// Подтверждает выполнение текущего назначения.
    /// </summary>
    public async Task<bool> ConfirmAsync(
        Guid profileId,
        long generation,
        AssignmentAction action,
        string? bindingId,
        CancellationToken ct)
    {
        if (action is not (AssignmentAction.Create or AssignmentAction.Update or AssignmentAction.Revoke))
        {
            throw new ArgumentOutOfRangeException(nameof(action));
        }

        if (action == AssignmentAction.Create)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        }

        await PrepareAsync(ct).ConfigureAwait(false);
        var profile = await _db.PersonalProfiles
            .SingleOrDefaultAsync(row => row.Id == profileId && row.Generation == generation, ct)
            .ConfigureAwait(false);
        if (profile is null || profile.PendingAction != action)
        {
            return false;
        }

        if (action == AssignmentAction.Create)
        {
            if (profile.Retiring || profile.BindingId is not null && profile.BindingId != bindingId)
            {
                return false;
            }

            profile.BindingId = bindingId;
            profile.Provisioned = true;
        }
        else if (action == AssignmentAction.Revoke)
        {
            profile.Retiring = false;
            profile.BindingId = null;
            profile.LegacyMember = null;
            profile.RemoteGrantId = null;
            profile.Provisioned = false;
        }

        profile.PendingAction = AssignmentAction.Keep;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task PrepareAsync(CancellationToken ct)
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Reconciliation requires a transaction.");
        }

        if (_db.ChangeTracker.HasChanges())
        {
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<PlannedProfile>> StoreAsync(
        Snapshot snapshot,
        CancellationToken ct,
        bool templateChanged = false)
    {
        var result = new List<PlannedProfile>();
        var revoked = new List<Guid>();
        foreach (var item in snapshot.Plans)
        {
            var change = item.Plan;
            if (change.Action == AssignmentAction.Keep)
            {
                result.Add(item);
                continue;
            }

            var profile = item.ProfileId is { } id
                ? snapshot.Profiles[id]
                : Create(change);
            if (change.Action == AssignmentAction.Update && profile.Adopted)
            {
                profile.Priority = change.Priority;
                if (templateChanged && profile.Protocol == AccessProtocol.Awg)
                {
                    profile.PendingAction = AssignmentAction.Update;
                }
                result.Add(item);
                continue;
            }

            if (profile.Generation == 0 || profile.Allowed != change.Allowed
                || profile.Priority != change.Priority || profile.PendingAction != change.Action)
            {
                if (change.Allowed && !profile.Allowed)
                {
                    profile.Provisioned = false;
                }
                else if (!change.Allowed && profile.BindingId is not null)
                {
                    profile.Retiring = true;
                    revoked.Add(profile.Id);
                }

                profile.Generation = checked(profile.Generation + 1);
                if (!change.Allowed && profile.RemoteGrantId.HasValue)
                {
                    profile.WithdrawnThrough = profile.Generation;
                }

                profile.PendingAction = change.Action;
                profile.Allowed = change.Allowed;
                profile.Priority = change.Priority;
            }

            var staged = new PlannedProfile(change, profile.Id, profile.Generation);
            result.Add(staged);
        }

        if (revoked.Count != 0)
        {
            var revision = Guid.NewGuid();
            await _db.ProfileAdmissions.Where(row => row.PersonalId != null && revoked.Contains(row.PersonalId.Value))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.ProtectedSecret, (string?)null)
                    .SetProperty(row => row.ActiveFlags, 0)
                    .SetProperty(row => row.Pending, false)
                    .SetProperty(row => row.Revision, revision), ct).ConfigureAwait(false);
        }

        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return result;
    }

    private PersonalProfileEntity Create(AssignmentPlan change)
    {
        var profile = new PersonalProfileEntity
        {
            Id = Guid.NewGuid(),
            DeviceId = change.DeviceId,
            ServerId = change.Target.ServerId,
            Protocol = change.Target.Protocol,
            InterfaceId = change.Target.InterfaceId,
        };
        _db.PersonalProfiles.Add(profile);
        return profile;
    }

    private async Task<Snapshot> ReadAsync(
        IQueryable<PersonalOwnerEntity> scope,
        IReadOnlyList<InterfaceSelection> selection,
        AssignmentSignals signals,
        bool track,
        CancellationToken ct,
        bool templateChanged = false,
        IReadOnlyList<InterfaceSelection>? adoptedPriorities = null)
    {
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(signals.ActiveProfiles);
        var owners = await scope.AsNoTracking().OrderBy(row => row.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var ownerIds = scope.Select(owner => owner.Id);
        var deviceQuery = _db.PersonalDevices.Where(device => ownerIds.Contains(device.OwnerId));
        var devices = await deviceQuery.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var exceptions = await _db.PersonalOverrides.AsNoTracking().Where(item => ownerIds.Contains(item.OwnerId))
            .ToArrayAsync(ct).ConfigureAwait(false);
        var deviceIds = deviceQuery.Select(device => device.Id);
        var profileQuery = _db.PersonalProfiles.Where(item => deviceIds.Contains(item.DeviceId));
        if (!track)
        {
            profileQuery = profileQuery.AsNoTracking();
        }

        var profiles = await profileQuery.ToArrayAsync(ct).ConfigureAwait(false);
        var byOwner = devices.ToLookup(device => device.OwnerId);
        var overrides = exceptions.ToLookup(item => item.OwnerId);
        var byDevice = profiles.ToLookup(item => item.DeviceId);
        var results = new List<PlannedProfile>();

        foreach (var owner in owners)
        {
            var members = byOwner[owner.Id].Select(device => new AccessDevice(device.Id, device.Allowed && !device.Revoked)
            {
                Prepared = device.InstallationHash is null && device.TokenHash is not null,
            }).ToArray();
            var included = overrides[owner.Id].Where(item => !item.Excluded).Select(Selection).ToArray();
            var excluded = overrides[owner.Id].Where(item => item.Excluded).Select(Target).ToArray();
            var assigned = members.SelectMany(device => byDevice[device.DeviceId]).ToArray();
            var previous = assigned.ToDictionary(Key);
            var current = assigned.Select(ToAssignment).ToArray();
            var request = new CompositionRequest(
                owner.Id,
                owner.Enabled,
                members,
                selection,
                included,
                excluded,
                current,
                signals.OfflineServers)
            {
                TemplateChanged = templateChanged,
                AdoptedPriorities = adoptedPriorities,
            };

            foreach (var plan in _composition.Plan(request))
            {
                var key = (plan.DeviceId, plan.Target);
                previous.TryGetValue(key, out var profile);
                var generation = profile?.Generation ?? 0;
                var entry = new PlannedProfile(plan, profile?.Id, generation);
                results.Add(entry);
            }
        }

        var indexed = profiles.ToDictionary(item => item.Id);
        return new Snapshot(results, indexed);

        CurrentAssignment ToAssignment(PersonalProfileEntity item)
        {
            var active = signals.ActiveProfiles.Contains(item.Id);
            var target = Target(item);
            return new CurrentAssignment(
                item.DeviceId,
                target,
                item.Priority,
                active,
                item.Provisioned,
                item.Allowed,
                item.PendingAction)
            {
                Adopted = item.Adopted,
            };
        }
    }

    private static (Guid, AccessInterface) Key(PersonalProfileEntity row)
    {
        var target = Target(row);
        return (row.DeviceId, target);
    }

    private static AccessInterface Target(PersonalProfileEntity row) =>
        new(row.ServerId, row.Protocol, row.InterfaceId);

    private static AccessInterface Target(PersonalOverrideEntity row) =>
        new(row.ServerId, row.Protocol, row.InterfaceId);

    private static InterfaceSelection Selection(PersonalTemplateTargetEntity row)
    {
        var target = new AccessInterface(row.ServerId, row.Protocol, row.InterfaceId);
        return new InterfaceSelection(target, row.Priority);
    }

    private static InterfaceSelection Selection(PersonalOverrideEntity row)
    {
        var target = Target(row);
        return new InterfaceSelection(target, row.Priority);
    }

    private sealed record Snapshot(
        IReadOnlyList<PlannedProfile> Plans,
        IReadOnlyDictionary<Guid, PersonalProfileEntity> Profiles);
}
