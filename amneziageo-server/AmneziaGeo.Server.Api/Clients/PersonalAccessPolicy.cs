using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal enum AccessChange
{
    Reconcile,
    Device,
    Owner,
    Publication,
}

internal enum AccessOutcome
{
    Accepted,
    NotFound,
    LimitReached,
    Blocked,
}

internal sealed record PersonalChange(Guid OwnerId, AccessChange Kind, bool Enabled = false, Guid? DeviceId = null);

internal sealed class PersonalAccessPolicy
{
    private static readonly AssignmentSignals Local = new(new HashSet<Guid>(), new HashSet<Guid>());
    private readonly AppDbContext _db;
    private readonly PersonalAssignmentStore _assignments;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAccessPolicy(
        AppDbContext db,
        PersonalAssignmentStore assignments)
    {
        _db = db;
        _assignments = assignments;
    }

    internal Task<AccessOutcome> ApplyAsync(PersonalChange change, CancellationToken ct) =>
        _db.AloneAsync(() => ApplyInTransactionAsync(change, ct), ct);

    private async Task<AccessOutcome> ApplyInTransactionAsync(PersonalChange change, CancellationToken ct)
    {
        var owner = await _db.PersonalOwners.SingleOrDefaultAsync(row => row.Id == change.OwnerId, ct)
            .ConfigureAwait(false);
        if (owner is null)
        {
            return AccessOutcome.NotFound;
        }

        switch (change.Kind)
        {
            case AccessChange.Device:
                var outcome = await DecideAsync(owner, change, ct).ConfigureAwait(false);
                if (outcome != AccessOutcome.Accepted)
                {
                    return outcome;
                }

                break;
            case AccessChange.Owner:
                owner.Enabled = change.Enabled;
                break;
            case AccessChange.Publication:
                var subscription = await _db.PersonalSubscriptions.SingleAsync(row => row.OwnerId == owner.Id, ct)
                    .ConfigureAwait(false);
                subscription.Published = change.Enabled;
                break;
            case AccessChange.Reconcile:
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        if (_db.ChangeTracker.HasChanges())
        {
            owner.Revision = checked(owner.Revision + 1);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (change.Kind != AccessChange.Publication)
        {
            await _assignments.ReconcileAsync(owner.Id, Local, ct).ConfigureAwait(false);
        }

        return AccessOutcome.Accepted;
    }

    private async Task<AccessOutcome> DecideAsync(
        PersonalOwnerEntity owner,
        PersonalChange change,
        CancellationToken ct)
    {
        var device = await _db.PersonalDevices.SingleOrDefaultAsync(
            row => row.OwnerId == owner.Id && row.Id == change.DeviceId, ct).ConfigureAwait(false);
        if (device is null)
        {
            return AccessOutcome.NotFound;
        }

        if (change.Enabled)
        {
            if (!owner.Enabled || device.InstallationHash is null && device.TokenHash is null)
            {
                return AccessOutcome.Blocked;
            }

            if (!device.Allowed && await PersonalDeviceRegistry.AtLimitAsync(_db, owner, ct).ConfigureAwait(false))
            {
                return AccessOutcome.LimitReached;
            }
        }

        device.Allowed = change.Enabled;
        device.Revoked = !change.Enabled;
        return AccessOutcome.Accepted;
    }
}
