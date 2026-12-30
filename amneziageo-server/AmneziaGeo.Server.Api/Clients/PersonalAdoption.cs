using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record AdoptionPlan(
    AdoptionReview Review,
    AdoptionSource[] Sources,
    AdoptionAdmission Admission,
    IReadOnlyDictionary<AccessInterface, int?> Priorities,
    string Request);

internal sealed class PersonalAdoption
{
    private readonly AppDbContext _db;
    private readonly PersonalOwnerRegistry _owners;
    private readonly PersonalDeviceRegistry _devices;
    private readonly PersonalPanelReader _reader;
    private readonly PersonalPanelCatalog _catalog;
    private readonly AdoptionCatalog _sources;
    private readonly PersonalAccessManager _manager;
    private readonly NativeXrayRuntime _runtime;
    private readonly EndpointKeeper _keeper;
    private readonly SemaphoreSlim _xrayWrites;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAdoption(
        AppDbContext db,
        PersonalOwnerRegistry owners,
        PersonalDeviceRegistry devices,
        PersonalPanelReader reader,
        PersonalPanelCatalog catalog,
        PersonalAccessManager manager,
        NativeXrayRuntime runtime,
        EndpointKeeper keeper,
        XrayInterfaceGate gate,
        IDataProtectionProvider protection,
        ILogger<PersonalAdoption> logger,
        TimeProvider clock)
    {
        _db = db;
        _owners = owners;
        _devices = devices;
        _reader = reader;
        _catalog = catalog;
        _sources = new AdoptionCatalog(protection, clock, logger);
        _manager = manager;
        _runtime = runtime;
        _keeper = keeper;
        _xrayWrites = gate.Writes;
        _clock = clock;
    }

    internal Task<AdoptionCandidate[]> ListAsync(CancellationToken ct) =>
        _db.AloneAsync(async () =>
        {
            var catalog = await _catalog.ReadAsync(ct).ConfigureAwait(false);
            var sources = await _sources.ReadAsync(_db, catalog.Interfaces, ct).ConfigureAwait(false);
            return sources.Select(row => row.Candidate).ToArray();
        }, ct);

    internal Task<AdoptionReview> PreviewAsync(AdoptionRequest request, CancellationToken ct) =>
        _db.AloneAsync(async () =>
        {
            var plan = await PlanAsync(request, ct).ConfigureAwait(false);
            return plan.Review;
        }, ct);

    internal async Task<AdoptionResult> ApplyAsync(AdoptionRequest request, CancellationToken ct)
    {
        Validate(request);
        if (request.Confirmation is not { Length: > 0 and <= 128 })
        {
            throw PanelFault.Stale();
        }

        var saved = default(AdoptionResult);
        await _manager.ApplyBatchAsync(async token =>
        {
            using var hold = request.Profiles.Any(row => row.Protocol == "awg")
                ? await _keeper.HoldAsync(token).ConfigureAwait(false)
                : null;
            if (request.Profiles.Any(row => row.Protocol == "xray"))
            {
                await _xrayWrites.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    saved = await _runtime.AdoptAsync(_db, state => SaveAsync(request, state, token), token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _xrayWrites.Release();
                }
            }
            else
            {
                saved = await _db.AloneAsync(() => SaveAsync(request, null, token), token).ConfigureAwait(false);
            }
            return [saved.OwnerId];
        }, ct).ConfigureAwait(false);
        return saved!;
    }

    private static void Validate(AdoptionRequest request)
    {
        if (request.Profiles is not { Length: > 0 and <= 128 }
            || request.Profiles.Any(row => row is null || row.Protocol is not ("awg" or "xray")
                || row.Id is not { Length: > 0 and <= 36 })
            || request.Profiles.Distinct().Count() != request.Profiles.Length
            || request.OwnerId.HasValue == !string.IsNullOrWhiteSpace(request.OwnerName)
            || request.DeviceId.HasValue == !string.IsNullOrWhiteSpace(request.DeviceName)
            || request.DeviceId.HasValue && !request.OwnerId.HasValue)
        {
            throw PanelFault.Invalid();
        }
    }

    private async Task<AdoptionPlan> PlanAsync(AdoptionRequest request, CancellationToken ct)
    {
        Validate(request);
        var snapshot = await _reader.ReadAsync(string.Empty, ct).ConfigureAwait(false);
        var state = snapshot.State;
        var owner = state.Owners.SingleOrDefault(row => row.Id == request.OwnerId);
        var device = owner?.Devices.SingleOrDefault(row => row.Id == request.DeviceId);
        if (owner is null && request.OwnerId.HasValue || device is null && request.DeviceId.HasValue)
        {
            throw PanelFault.Missing();
        }
        if (owner is { Enabled: false } or { Published: false } || device is { Revoked: true } or { Allowed: false }
            || device is { Bound: false, Invitable: false })
        {
            throw PanelFault.Blocked();
        }

        var name = owner?.Name ?? PersonalDeviceRegistry.DisplayName(request.OwnerName!);
        if (owner is null && state.Owners.Any(row => string.Equals(row.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw PanelFault.Duplicate();
        }
        if (device is null && owner is { DeviceLimit: > 0 }
            && owner.Devices.Count(row => row.Allowed && !row.Revoked) >= owner.DeviceLimit)
        {
            throw PanelFault.Limit();
        }

        var label = device?.Name ?? await _devices.DeviceNameAsync(owner?.Id ?? Guid.Empty, null, request.DeviceName!, ct)
            .ConfigureAwait(false);
        var entries = await _sources.ReadAsync(_db, state.Interfaces, ct).ConfigureAwait(false);
        var keys = request.Profiles.ToHashSet();
        var sources = entries.Where(row => keys.Contains(row.Key)).ToArray();
        if (sources.Length != keys.Count)
        {
            throw PanelFault.Adoption("occupied");
        }
        var targets = new HashSet<AccessInterface>();
        foreach (var source in sources)
        {
            if (source.Candidate.Conflict is { } reason)
            {
                throw PanelFault.Adoption(reason);
            }
            if (!targets.Add(source.Target) || device?.Profiles.Any(row => row.Target() == source.Target) == true)
            {
                throw PanelFault.Adoption("occupied");
            }
        }

        var accountIds = sources.Where(row => row.Link is not null).Select(row => row.Link!.ClientId).ToHashSet();
        if (accountIds.Count > 1 || accountIds.Count == 1 && device is not null
            && await _db.XrayClients.AnyAsync(row => row.PersonalDeviceId == device.Id, ct).ConfigureAwait(false))
        {
            throw PanelFault.Adoption("credentials");
        }
        if (entries.Any(row => row.Link is { } link && accountIds.Contains(link.ClientId) && !keys.Contains(row.Key)))
        {
            throw PanelFault.Adoption("incomplete");
        }

        var selection = owner?.Effective ?? state.Templates.Single(row => row.Id is null).Selection;
        var automatic = new List<AdoptionTarget>();
        if (device?.Bound != true)
        {
            foreach (var item in selection)
            {
                var target = item.Target();
                if (targets.Contains(target) || device?.Profiles.Any(row => row.Target() == target) == true)
                {
                    continue;
                }
                var entry = state.Interfaces.Single(row => row.Target() == target);
                var other = new AdoptionTarget(entry.Protocol, entry.Server, entry.Name);
                automatic.Add(other);
            }
        }

        var draft = request with { Confirmation = null };
        var hash = PanelRevision.Of(draft);
        var profiles = sources.Select(row => row.Candidate).ToArray();
        var identity = sources.Select(row => new { row.Stamp, row.Target }).ToArray();
        var restartXray = sources.Count(row => row.Link is not null) > 1;
        var admission = await AdoptionAdmission.ReadAsync(_db, sources, owner?.TemplateId, ct).ConfigureAwait(false);
        var plan = new { hash, name, label, owner?.Stamp, device?.Bound, selection, identity, profiles, automatic, restartXray,
            access = admission.Stamp };
        var confirmation = PanelRevision.Of(plan);
        var additions = automatic.ToArray();
        var review = new AdoptionReview(confirmation, name, label, profiles, additions, restartXray);
        var priorities = selection.ToDictionary(item => item.Target(), item => item.Priority);
        if (owner is not null)
        {
            foreach (var profile in owner.Devices.SelectMany(member => member.Profiles))
            {
                if (profile is { Adopted: true, Provisioned: true, Allowed: true, Retiring: false, Priority: { } rank })
                {
                    var target = profile.Target();
                    priorities.TryAdd(target, rank);
                }
            }
        }

        return new AdoptionPlan(review, sources, admission, priorities, hash);
    }

    private async Task<AdoptionResult> SaveAsync(
        AdoptionRequest request,
        NativeXrayState? state,
        CancellationToken ct)
    {
        var receipts = _db.Set<PersonalAdoptionEntity>();
        var previous = await receipts.AsNoTracking().SingleOrDefaultAsync(r => r.Confirmation == request.Confirmation, ct)
            .ConfigureAwait(false);
        if (previous is not null)
        {
            var draft = request with { Confirmation = null };
            if (previous.Request != PanelRevision.Of(draft))
            {
                throw PanelFault.Stale();
            }
            return new AdoptionResult(previous.OwnerId, previous.DeviceId);
        }

        var plan = await PlanAsync(request, ct).ConfigureAwait(false);
        if (plan.Review.Confirmation != request.Confirmation)
        {
            throw PanelFault.Stale();
        }

        var ownerId = request.OwnerId ?? Guid.NewGuid();
        if (!request.OwnerId.HasValue)
        {
            var owner = new PersonalOwnerDraft(ownerId, plan.Review.OwnerName, null, 0, true);
            await _owners.RegisterAsync(owner, ct).ConfigureAwait(false);
        }
        var device = request.DeviceId is { } id
            ? await _db.PersonalDevices.SingleAsync(d => d.Id == id && d.OwnerId == ownerId, ct).ConfigureAwait(false)
            : await _devices.PrepareAsync(ownerId, plan.Review.DeviceName, ct).ConfigureAwait(false);
        var receipt = new PersonalAdoptionEntity
        {
            Confirmation = plan.Review.Confirmation,
            Request = plan.Request,
            OwnerId = ownerId,
            DeviceId = device.Id,
        };
        receipts.Add(receipt);
        if (state is not null)
        {
            await AdoptionHistory.BindAccountAsync(_db, state, plan.Sources, receipt, ct).ConfigureAwait(false);
        }
        var current = await _db.PersonalOwners.SingleAsync(row => row.Id == ownerId, ct).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        foreach (var source in plan.Sources)
        {
            var entry = source.Candidate;
            var member = entry.Protocol == "awg" ? entry.Id : "xray-" + entry.Id;
            var priority = plan.Priorities.GetValueOrDefault(source.Target);
            var profile = new PersonalProfileEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = device.Id,
                ServerId = source.Target.ServerId,
                Protocol = source.Target.Protocol,
                InterfaceId = source.Target.InterfaceId,
                Priority = priority,
                ClientSettingsJson = source.Peer?.ClientSettingsJson ?? source.Link?.ClientSettingsJson,
                Adopted = true,
                LegacyMember = member,
                BindingId = entry.Id,
                Name = entry.Name,
                Generation = 1,
                Provisioned = true,
                PendingAction = source.Peer is { } peer && peer.TemplateId != current.TemplateId
                    ? AssignmentAction.Update
                    : AssignmentAction.Keep,
                Allowed = true,
            };
            _db.PersonalProfiles.Add(profile);
            plan.Admission.Transfer(_db, source, profile.Id);
            await AdoptionHistory.ImportAsync(_db, device, profile, source, now, ct).ConfigureAwait(false);
        }
        current.Revision = checked(current.Revision + 1);
        device.PublishedHash = null;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return new AdoptionResult(ownerId, device.Id);
    }
}
