using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal static class AdoptionHistory
{
    internal static async Task BindAccountAsync(
        AppDbContext db,
        NativeXrayState state,
        AdoptionSource[] entries,
        PersonalAdoptionEntity receipt,
        CancellationToken ct)
    {
        var links = entries.Where(entry => entry.Link is not null).ToArray();
        var original = links[0].Link!.Client;
        var index = state.Clients.FindIndex(row => row.Email == original.ProviderEmail);
        if (state.PanelId != original.PanelId || index < 0)
        {
            throw PanelFault.Stale();
        }

        var client = state.Clients[index];
        var inbounds = links.Select(row => row.Inbound!.Value).ToHashSet();
        if (client.Bindings is not null || !inbounds.SetEquals(client.InboundIds)
            || state.Clients.Count(row => row.Credential == client.Credential) != 1)
        {
            throw PanelFault.Adoption("credentials");
        }

        var account = await db.XrayClients.SingleAsync(row => row.Id == original.Id, ct).ConfigureAwait(false);
        account.PersonalDeviceId = receipt.DeviceId;
        account.SubscriptionId = string.Empty;
        var bindings = new Dictionary<int, NativeXrayBinding>();
        var aggregate = links[0].Policy!;
        var unassignedUp = aggregate.Upload;
        var unassignedDown = aggregate.Download;
        foreach (var source in links)
        {
            var link = source.Link!;
            var binding = new NativeXrayBinding(link.Id, link.Upload, link.Download)
            {
                OriginalEmail = links.Length == 1 ? client.Email : null,
            };
            bindings.Add(source.Inbound!.Value, binding);
            unassignedUp = unassignedUp > link.Upload ? unassignedUp - link.Upload : 0;
            unassignedDown = unassignedDown > link.Download ? unassignedDown - link.Download : 0;
        }
        state.Clients[index] = client with { Bindings = bindings };
        if (links.Length == 1)
        {
            var id = links[0].Link!.Id;
            var saved = await db.XrayConfigurations.SingleAsync(row => row.Id == id, ct).ConfigureAwait(false);
            saved.PreserveProviderEmail = true;
        }
        else
        {
            receipt.LegacyName = original.Name;
            receipt.LegacyUpload = unassignedUp;
            receipt.LegacyDownload = unassignedDown;
        }
    }

    internal static async Task ImportAsync(
        AppDbContext db,
        PersonalDeviceEntity device,
        PersonalProfileEntity profile,
        AdoptionSource source,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var account = TrafficTarget.Describe(profile, device.OwnerId, device.Name);
        db.Set<ProfileTrafficEntity>().Add(account);
        var days = db.Set<ProfileDayEntity>();
        if (source.Peer is { } peer)
        {
            var client = await db.Clients.SingleAsync(row => row.Id == peer.Id, ct).ConfigureAwait(false);
            client.SubscriptionId = string.Empty;
            var history = await db.Traffic.AsNoTracking().Where(row => row.ClientId == peer.Id)
                .OrderBy(row => row.Day).ToArrayAsync(ct).ConfigureAwait(false);
            var anchors = await db.TrafficPeriods.AsNoTracking().Where(row => row.ClientId == peer.Id)
                .ToArrayAsync(ct).ConfigureAwait(false);
            var latest = anchors.MaxBy(row => row.ObservedUtc);
            var last = history.LastOrDefault();
            account.Source = latest?.Generation ?? string.Empty;
            account.SeenUpload = last?.SeenRx ?? latest?.SeenRx ?? 0;
            account.SeenDownload = last?.SeenTx ?? latest?.SeenTx ?? 0;
            account.Updated = latest?.ObservedUtc.ToUnixTimeMilliseconds() ?? 0;
            foreach (var day in history)
            {
                Add(day.Day.DayNumber, day.Rx, day.Tx);
            }
        }
        else
        {
            var link = source.Link!;
            var single = await db.XrayConfigurations.CountAsync(row => row.ClientId == link.ClientId, ct)
                .ConfigureAwait(false) == 1;
            var up = single ? Math.Max(source.Policy!.Upload, link.Upload) : link.Upload;
            var down = single ? Math.Max(source.Policy!.Download, link.Download) : link.Download;
            account.Source = source.Candidate.Id;
            account.SeenUpload = link.Upload;
            account.SeenDownload = link.Download;
            if (up > 0 || down > 0)
            {
                var day = Traffic.TrafficHistory.Day(now);
                Add(day, up, down);
            }
        }

        void Add(int day, long upload, long download)
        {
            var record = new ProfileDayEntity
            {
                ProfileId = profile.Id,
                Day = day,
                Upload = upload,
                Download = download,
                Revision = 1,
            };
            days.Add(record);
        }
    }
}
