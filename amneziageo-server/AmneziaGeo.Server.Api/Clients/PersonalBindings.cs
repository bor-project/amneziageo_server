using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal static class PersonalBindings
{
    internal static async Task<IProfileBinding> RequireAsync(
        AppDbContext db,
        PersonalGrant grant,
        AccessProtocol protocol,
        CancellationToken ct)
    {
        if (grant.Delegated)
        {
            var delegated = db.Set<DelegatedProfileEntity>();
            var row = await FindAsync(delegated).ConfigureAwait(false);
            if (row.Allowed && !row.Retiring && !await DelegatedBindings.IsGrantedAsync(db, row, ct).ConfigureAwait(false))
            {
                throw new DbUpdateConcurrencyException("Delegated access changed.");
            }

            return row;
        }

        return await FindAsync(db.PersonalProfiles).ConfigureAwait(false);

        async Task<T> FindAsync<T>(IQueryable<T> profiles) where T : class, IProfileBinding
        {
            var source = protocol == AccessProtocol.Awg ? profiles : profiles.AsNoTracking();
            return await source.SingleOrDefaultAsync(row => row.Id == grant.ProfileId && row.DeviceId == grant.DeviceId
                && row.ServerId == grant.ServerId && row.Protocol == protocol && row.InterfaceId == grant.InterfaceId, ct)
                .ConfigureAwait(false) ?? throw new DbUpdateConcurrencyException("Personal binding changed.");
        }
    }

    internal static IQueryable<Guid> Available(AppDbContext db, IProfileBinding profile)
    {
        var pending = db.PendingTrafficLimits();
        if (profile is DelegatedProfileEntity delegated)
        {
            var assignments = db.Set<DelegatedProfileEntity>()
                .Where(row => row.PeerId == delegated.PeerId && row.OriginId == delegated.OriginId
                    && row.LinkId == delegated.LinkId && row.GrantId == delegated.GrantId);
            return Current(assignments);
        }

        var unconfirmed = db.AwaitingInitialTrafficLimits();
        return Current(db.PersonalProfiles).Where(id => !unconfirmed.Any(profileId => profileId == id));

        IQueryable<Guid> Current<T>(IQueryable<T> profiles) where T : class, IProfileBinding =>
            profiles.Where(row => row.Id == profile.Id && row.Generation == profile.Generation
                && row.ServerId == profile.ServerId && row.DeviceId == profile.DeviceId
                && row.Protocol == profile.Protocol && row.InterfaceId == profile.InterfaceId
                && row.BindingId == profile.BindingId && row.Allowed && row.Provisioned
                && !row.Retiring && row.PendingAction == AssignmentAction.Keep
                && !pending.Any(id => id == row.Id))
                .Select(row => row.Id);
    }
}
