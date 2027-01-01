using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record ProfileUsage(Guid Id, long Upload, long Download);

internal sealed record PersonalUsage(
    string Purpose,
    Guid Issuer,
    Guid Subscription,
    Guid Device,
    long Version,
    DateTimeOffset? AsOfUtc,
    bool Complete,
    TrafficAmount Total,
    TrafficAmount Current,
    ProfileUsage[] Profiles)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Protocol { get; init; }

    internal static async Task<PersonalResponse> ReadAsync(
        AppDbContext db,
        FederationSigningIdentity identity,
        Guid subscription,
        PersonalDeviceEntity device,
        DateTimeOffset now,
        CancellationToken ct,
        AccessProtocol? protocol = null)
    {
        var history = await TrafficHistory.ReadAsync(db, device.OwnerId, now, ct).ConfigureAwait(false);
        var total = default(TrafficAmount);
        var current = default(TrafficAmount);
        var oldest = default(DateTimeOffset?);
        var complete = true;
        var profiles = new List<ProfileUsage>();
        var fresh = now.AddMinutes(-2).ToUnixTimeMilliseconds();
        foreach (var target in history.Targets)
        {
            var account = target.Account;
            var bytes = history.Amount(account.Id);
            total += bytes;
            if (target.Current)
            {
                complete &= account.Updated >= fresh && account.Error != "unavailable";
                if (account.Updated > 0)
                {
                    var updated = DateTimeOffset.FromUnixTimeMilliseconds(account.Updated);
                    if (oldest is null || oldest > updated)
                    {
                        oldest = updated;
                    }
                }
            }

            if (account.DeviceId != device.Id)
            {
                continue;
            }

            current += bytes;
            if (target.Profile is { Allowed: true, Retiring: false } profile && account.Updated > 0
                && (protocol is null || profile.Protocol == protocol))
            {
                var item = new ProfileUsage(account.Id, bytes.Upload, bytes.Download);
                profiles.Add(item);
            }
        }

        var values = profiles.OrderBy(p => p.Id).ToArray();
        var choice = PersonalSelection.Code(protocol);
        var publication = PersonalPublicationState.Read(device, choice);
        var report = new PersonalUsage(
            "personal-usage-v1", identity.ServerId, subscription, device.Id, publication.Version,
            oldest, complete, total, current, values) { Protocol = choice };
        var envelope = FederationSignatures.SignDocument(identity, report);
        var body = JsonSerializer.Serialize(envelope, FederationProtocol.Json);
        return new PersonalResponse(StatusCodes.Status200OK, body);
    }
}
