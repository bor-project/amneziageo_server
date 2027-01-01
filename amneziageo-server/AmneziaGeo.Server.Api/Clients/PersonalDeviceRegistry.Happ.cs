using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed partial class PersonalDeviceRegistry
{
    private static string HappInstallation(Guid owner, Guid device) =>
        Fingerprint(owner, "happ-installation", device.ToString("D"));

    internal Task<PersonalAdmission> RequestHappAsync(
        PersonalHappGrant grant,
        bool activate,
        CancellationToken ct)
    {
        if (!IsKey(grant.Token))
        {
            return Task.FromResult(Denied);
        }

        var bytes = RefreshTokenStore.Fingerprint(grant.Token);
        var token = Convert.ToHexStringLower(bytes);
        return _db.AloneAsync(VerifyAsync, ct);

        async Task<PersonalAdmission> VerifyAsync()
        {
            var row = await (from device in _db.PersonalDevices.AsNoTracking()
                join owner in _db.PersonalOwners.AsNoTracking() on device.OwnerId equals owner.Id
                join subscription in _db.PersonalSubscriptions.AsNoTracking() on owner.Id equals subscription.OwnerId
                where device.Id == grant.Device && subscription.Id == grant.Subscription && device.TokenHash == token
                select new { Device = device, Owner = owner, Subscription = subscription })
                .SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (row is null)
            {
                return Denied;
            }

            var state = State(row.Owner, row.Subscription, row.Device);
            if (state != AdmissionStatus.Allowed)
            {
                return new PersonalAdmission(state, row.Owner.Id, row.Device.Id);
            }

            var bound = row.Device.InstallationHash is null;
            if (bound && !activate)
            {
                return new PersonalAdmission(AdmissionStatus.Pending, row.Owner.Id, row.Device.Id);
            }

            if (activate)
            {
                var installation = row.Device.InstallationHash ?? HappInstallation(row.Owner.Id, row.Device.Id);
                var seen = _clock.GetUtcNow().UtcDateTime;
                await _db.PersonalDevices.Where(device => device.Id == row.Device.Id)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(device => device.InstallationHash, installation)
                        .SetProperty(device => device.LastSeenUtc, seen), ct).ConfigureAwait(false);
                if (bound)
                {
                    await _store.ReconcileAsync(row.Owner.Id, Local, ct).ConfigureAwait(false);
                }
            }

            return new PersonalAdmission(state, row.Owner.Id, row.Device.Id, BoundNow: bound);
        }
    }
}
