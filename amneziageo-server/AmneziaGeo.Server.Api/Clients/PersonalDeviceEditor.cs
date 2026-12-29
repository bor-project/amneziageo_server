using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PanelName(string Name, string Stamp);

internal sealed class PersonalDeviceEditor
{
    private readonly AppDbContext _db;
    private readonly PersonalDeviceRegistry _devices;
    private readonly PersonalPanelReader _reader;
    private readonly SubscriptionChanges _changes;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalDeviceEditor(
        AppDbContext db,
        PersonalDeviceRegistry devices,
        PersonalPanelReader reader,
        SubscriptionChanges changes)
    {
        _db = db;
        _devices = devices;
        _reader = reader;
        _changes = changes;
    }

    internal Task<Guid> PrepareAsync(
        Guid ownerId,
        PanelName draft,
        CancellationToken ct) => _db.AloneAsync(async () =>
        {
            await VerifyAsync(ownerId, draft.Stamp, ct).ConfigureAwait(false);
            var device = await _devices.PrepareAsync(ownerId, draft.Name, ct).ConfigureAwait(false);
            return device.Id;
        }, ct);

    internal async Task RenameAsync(
        Guid ownerId,
        Guid deviceId,
        Guid? profileId,
        PanelName draft,
        CancellationToken ct)
    {
        await _db.AloneAsync(SaveAsync, ct).ConfigureAwait(false);
        _changes.Published();

        async Task SaveAsync()
        {
            await VerifyAsync(ownerId, draft.Stamp, ct).ConfigureAwait(false);
            var device = await _db.PersonalDevices.SingleOrDefaultAsync(d => d.OwnerId == ownerId && d.Id == deviceId, ct)
                .ConfigureAwait(false) ?? throw PanelFault.Missing();
            if (profileId is { } id)
            {
                var name = PersonalDeviceRegistry.DisplayName(draft.Name);
                var profiles = await _db.PersonalProfiles.Where(p => p.DeviceId == deviceId).ToArrayAsync(ct)
                    .ConfigureAwait(false);
                var profile = profiles.SingleOrDefault(p => p.Id == id) ?? throw PanelFault.Missing();
                if (profiles.Any(p => p.Id != id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw PanelFault.Duplicate();
                }

                profile.Name = name;
            }
            else
            {
                device.Name = await _devices.DeviceNameAsync(ownerId, deviceId, draft.Name, ct).ConfigureAwait(false);
            }

            if (_db.ChangeTracker.HasChanges())
            {
                var owner = await _db.PersonalOwners.SingleAsync(o => o.Id == ownerId, ct).ConfigureAwait(false);
                owner.Revision = checked(owner.Revision + 1);
                if (profileId.HasValue)
                {
                    device.PublishedHash = null;
                }

                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private async Task VerifyAsync(
        Guid ownerId,
        string stamp,
        CancellationToken ct)
    {
        var snapshot = await _reader.ReadAsync(string.Empty, ct).ConfigureAwait(false);
        var owner = snapshot.State.Owners.SingleOrDefault(o => o.Id == ownerId) ?? throw PanelFault.Missing();
        if (owner.Stamp != stamp)
        {
            throw PanelFault.Changed();
        }
    }
}
