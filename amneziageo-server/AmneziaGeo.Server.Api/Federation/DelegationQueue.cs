using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class DelegationQueue
{
    private readonly AppDbContext _db;
    private readonly PersonalAssignmentStore _store;
    private readonly IPersonalExchange _exchange;
    private readonly SubscriptionChanges _changes;
    private readonly FederationStore _servers;
    private readonly DelegationSignal _signal;

    /// <summary>
    /// ctor
    /// </summary>
    public DelegationQueue(
        AppDbContext db,
        PersonalAssignmentStore store,
        IPersonalExchange exchange,
        SubscriptionChanges changes,
        FederationStore servers,
        DelegationSignal signal)
    {
        _db = db;
        _store = store;
        _exchange = exchange;
        _changes = changes;
        _servers = servers;
        _signal = signal;
    }

    internal async Task<bool> SendAsync(
        Guid id,
        FederationExchangeState peer,
        DelegationSnapshot? catalog,
        CancellationToken ct)
    {
        var work = await _db.AloneAsync(() => PrepareAsync(id, peer, catalog, ct), ct).ConfigureAwait(false);
        if (work is null)
        {
            return true;
        }

        var (profile, request) = work;
        if (request.Grant is not null)
        {
            var response = await _exchange.SendAsync(profile.ServerId, request, ct).ConfigureAwait(false);
            if (response is not { Status: "ok" })
            {
                return response is not null;
            }
        }

        _db.Entry(profile).State = EntityState.Detached;
        var applied = await _db.AloneAsync(() => ConfirmAsync(profile, peer, ct), ct).ConfigureAwait(false);
        if (applied)
        {
            _changes.Published();
            if (profile.Retiring && profile.Allowed)
            {
                _signal.Wake();
            }
        }

        return true;
    }

    private async Task<Dispatch?> PrepareAsync(
        Guid id,
        FederationExchangeState peer,
        DelegationSnapshot? catalog,
        CancellationToken ct)
    {
        var server = peer.Peer.Id;
        var row = await _db.PersonalProfiles.SingleOrDefaultAsync(p => p.Id == id && p.ServerId == server, ct)
            .ConfigureAwait(false);
        if (row is null || !await PersonalExchange.CurrentAsync(_servers, peer, ct).ConfigureAwait(false))
        {
            return null;
        }

        var target = new AccessInterface(server, row.Protocol, row.InterfaceId);
        var protocol = PanelTarget.Code(row.Protocol);
        var granted = catalog?.Entries.GetValueOrDefault(target);
        var previous = row.RemoteGrantId;
        if (row.Allowed && !row.Retiring && previous.HasValue && catalog is not null && granted?.Grant != previous)
        {
            row.Retiring = true;
            row.Provisioned = false;
            row.Generation = checked(row.Generation + 2);
            row.WithdrawnThrough = row.Generation - 1;
            row.PendingAction = AssignmentAction.Create;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            _changes.Published();
        }

        if (row.PendingAction == AssignmentAction.Keep)
        {
            return null;
        }

        if (!row.Allowed || row.Retiring)
        {
            if (row.BindingId is not null && previous is null)
            {
                return null;
            }

            var generation = row.Allowed ? checked(row.Generation - 1) : row.Generation;
            var release = new DelegationRequest("revoke", row.Id, generation, protocol, row.InterfaceId, previous);
            return new Dispatch(row, release);
        }

        if (granted is not { Available: true } || catalog?.Link != peer.Credentials?.LinkId)
        {
            return null;
        }

        var eligible = await _db.PersonalDevices.AnyAsync(d => d.Id == row.DeviceId && d.Allowed && !d.Revoked
            && d.InstallationHash != null && _db.PersonalOwners.Any(o => o.Id == d.OwnerId && o.Enabled), ct)
            .ConfigureAwait(false);
        if (!eligible)
        {
            return null;
        }

        if (row.BindingId is null)
        {
            row.BindingId = row.Id.ToString("D");
            row.RemoteGrantId = granted.Grant;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        var action = row.PendingAction == AssignmentAction.Create ? "create" : "update";
        var command = new DelegationRequest(action, row.Id, row.Generation, protocol, row.InterfaceId, granted.Grant);
        return new Dispatch(row, command);
    }

    private async Task<bool> ConfirmAsync(
        PersonalProfileEntity profile,
        FederationExchangeState peer,
        CancellationToken ct)
    {
        var row = await _db.PersonalProfiles.SingleOrDefaultAsync(p => p.Id == profile.Id, ct).ConfigureAwait(false);
        if (row is null || row.Generation != profile.Generation || row.PendingAction != profile.PendingAction
            || row.BindingId != profile.BindingId || row.Retiring != profile.Retiring
            || !await PersonalExchange.CurrentAsync(_servers, peer, ct).ConfigureAwait(false))
        {
            return false;
        }

        if (row.Retiring && row.Allowed)
        {
            row.BindingId = null;
            row.RemoteGrantId = null;
            row.Provisioned = false;
            row.Retiring = false;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }

        return await _store.ConfirmAsync(row.Id, row.Generation, row.PendingAction, row.BindingId, ct)
            .ConfigureAwait(false);
    }

    private sealed record Dispatch(PersonalProfileEntity Profile, DelegationRequest Request);
}
