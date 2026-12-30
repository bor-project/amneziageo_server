using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record LocalOperation(
    Guid ProfileId,
    Guid DeviceId,
    AccessProtocol Protocol,
    long Generation,
    AssignmentAction Action,
    bool Retiring);

internal sealed class PersonalLocalProfiles
{
    private readonly AppDbContext _db;
    private readonly PersonalAssignmentStore _store;
    private readonly FederationStore _servers;
    private readonly LocalComponents _components;
    private readonly XrayRouteSignal? _routes;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalLocalProfiles(
        AppDbContext db,
        PersonalAssignmentStore store,
        FederationStore servers,
        LocalComponents components,
        XrayRouteSignal? routes = null)
    {
        _db = db;
        _store = store;
        _servers = servers;
        _components = components;
        _routes = routes;
    }

    internal async Task<Guid[]> PendingOwnersAsync(CancellationToken ct)
    {
        var pending = _db.PersonalProfiles.Where(p => p.PendingAction != AssignmentAction.Keep);
        if (!await pending.AnyAsync(ct).ConfigureAwait(false))
        {
            return [];
        }

        var server = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var owners =
            from profile in pending
            join device in _db.PersonalDevices on profile.DeviceId equals device.Id
            where profile.ServerId == server
            select device.OwnerId;
        return await owners.Distinct().ToArrayAsync(ct).ConfigureAwait(false);
    }

    internal async Task<LocalOperation[]> PendingAsync(Guid ownerId, CancellationToken ct)
    {
        var server = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var operations =
            from profile in _db.PersonalProfiles
            join device in _db.PersonalDevices on profile.DeviceId equals device.Id
            where device.OwnerId == ownerId && profile.ServerId == server
                && profile.PendingAction != AssignmentAction.Keep
            orderby profile.Id
            select new LocalOperation(
                profile.Id,
                profile.DeviceId,
                profile.Protocol,
                profile.Generation,
                profile.PendingAction,
                profile.Retiring);
        return await operations.ToArrayAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Применяет одно поколение локального назначения.
    /// </summary>
    internal async Task ExecuteAsync(
        LocalOperation operation,
        IPersonalProvisioner provisioner,
        bool release,
        CancellationToken ct)
    {
        var server = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var profile = await _db.PersonalProfiles.SingleAsync(p => p.Id == operation.ProfileId
            && p.ServerId == server && p.DeviceId == operation.DeviceId && p.Protocol == operation.Protocol
            && p.Generation == operation.Generation && p.PendingAction == operation.Action, ct).ConfigureAwait(false);
        if (provisioner.Protocol != operation.Protocol
            || release != (profile.Retiring || operation.Action == AssignmentAction.Revoke))
        {
            throw new DbUpdateConcurrencyException("Personal assignment changed.");
        }

        var device = await _db.PersonalDevices.AsNoTracking().SingleAsync(d => d.Id == profile.DeviceId, ct)
            .ConfigureAwait(false);
        var owner = await _db.PersonalOwners.AsNoTracking().SingleAsync(o => o.Id == device.OwnerId, ct)
            .ConfigureAwait(false);
        if (!release)
        {
            var transferred = operation is { Protocol: AccessProtocol.Awg, Action: AssignmentAction.Update }
                && profile is { Adopted: true, Provisioned: true, BindingId: not null, LegacyMember: not null }
                && device.TokenHash is not null;
            if (!profile.Allowed || !owner.Enabled || !device.Allowed || device.Revoked
                || device.InstallationHash is null && !transferred
                || operation.Protocol == AccessProtocol.Awg && !_components.Roles.Amnezia)
            {
                throw new InvalidOperationException("The assignment is not available on this server.");
            }

            if (operation.Action == AssignmentAction.Create
                && operation.Protocol == AccessProtocol.Xray && profile.BindingId is null)
            {
                var binding = Guid.NewGuid();
                profile.BindingId = binding.ToString("D");
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }

        var grant = new PersonalGrant(
            profile.Id,
            device.Id,
            profile.ServerId,
            profile.InterfaceId,
            profile.BindingId,
            owner.Name,
            device.Name,
            owner.TemplateId);
        if (release)
        {
            await provisioner.RevokeAsync(grant, ct).ConfigureAwait(false);
            await TrafficTransfer.SuspendAsync(_db, profile.Id, ct).ConfigureAwait(false);
            if (operation.Action != AssignmentAction.Revoke)
            {
                profile.BindingId = null;
                profile.LegacyMember = null;
                profile.Retiring = false;
                profile.Provisioned = false;
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
                return;
            }
        }
        else if (operation.Action == AssignmentAction.Create || operation.Protocol == AccessProtocol.Awg)
        {
            await provisioner.EnsureAsync(grant, ct).ConfigureAwait(false);
        }

        if (!release && operation.Protocol == AccessProtocol.Xray && _routes is not null)
        {
            await _routes.ConfirmProfileAsync(profile.Id, owner.Id, owner.TemplateId, CommitAsync).ConfigureAwait(false);
        }
        else
        {
            await CommitAsync().ConfigureAwait(false);
        }

        Task CommitAsync() => _db.AloneAsync(ConfirmAsync, ct);

        async Task ConfirmAsync()
        {
            var confirmed = await _store.ConfirmAsync(profile.Id, operation.Generation, operation.Action, profile.BindingId, ct)
                .ConfigureAwait(false);
            if (!confirmed)
            {
                throw new DbUpdateConcurrencyException("The operation no longer matches the assignment.");
            }
        }
    }
}
