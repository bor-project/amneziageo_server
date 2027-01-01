using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed partial class PersonalPublication
{
    internal sealed record HappParts(
        IReadOnlyList<string> Links,
        IReadOnlyList<string> Members,
        MixedRoutingSnapshot? Routing,
        string? Error);

    internal async Task<HappParts> ReadHappAsync(
        PersonalPublisher publisher,
        Guid device,
        string? hardware,
        bool activate,
        ProfileAdmission admission,
        CancellationToken ct)
    {
        var rows = await _db.PersonalProfiles.AsNoTracking()
            .Where(item => item.DeviceId == device && item.Protocol == AccessProtocol.Xray && item.Allowed
                && item.Provisioned && !item.Retiring && item.PendingAction == AssignmentAction.Keep)
            .OrderBy(item => item.Priority == null).ThenBy(item => item.Priority).ThenBy(item => item.Id)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var links = new List<string>();
        var members = new List<MixedProfileData>();
        var presetIds = await ReadPresetIdsAsync(publisher, ct).ConfigureAwait(false);
        var error = default(string);
        foreach (var row in rows)
        {
            var id = row.Id.ToString("D");
            var presented = await ReadFileAsync(row, id).ConfigureAwait(false);
            if (presented.File is not { } offered)
            {
                error ??= presented.Error;
                continue;
            }

            var file = await _delivery.ApplyAsync(publisher, row, offered, ct).ConfigureAwait(false);
            if (file is null)
            {
                error ??= "access-unavailable";
                continue;
            }

            var parts = file.Body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            links.AddRange(parts);
            var route = file.Routes;
            var network = route is { State: "ready" }
                ? new MixedRouteData(false, route.Addresses ?? [], route.Dns ?? [], route.FakeDns == true, route.Pools ?? []) : null;
            var member = new MixedProfileData(id, network, presetIds.Ids, presetIds.Only);
            members.Add(member);
        }

        var ids = members.Select(item => item.Id).ToArray();
        var snapshot = new MixedRoutingSnapshot([.. members], presetIds.Presets, null);
        return new HappParts(links, ids, snapshot, error);

        async Task<HappFile> ReadFileAsync(PersonalProfileEntity profile, string key)
        {
            var policy = await admission.ReadAsync("personal", key, ct).ConfigureAwait(false);
            if (policy.AmneziaGeoOnly)
            {
                return new HappFile(null, "amneziageo-required");
            }
            if (policy.BindDevice && hardware is null)
            {
                return new HappFile(null, "device-id-required");
            }

            if (profile.ServerId == publisher.Server)
            {
                return _xray is IPersonalHappFileSource source
                    ? await source.ReadHappAsync(profile, publisher.Host, hardware, activate, ct).ConfigureAwait(false)
                    : new HappFile(null, "access-unavailable");
            }

            if (policy.BindDevice)
            {
                return new HappFile(null, "remote-device-binding");
            }

            var file = await this.ReadFileAsync(publisher, profile, ct).ConfigureAwait(false);
            return new HappFile(file, file is null ? "access-unavailable" : null);
        }
    }

    private async Task<(JsonElement[] Presets, string[] Ids, bool Only)> ReadPresetIdsAsync(
        PersonalPublisher publisher,
        CancellationToken ct)
    {
        var catalog = await _catalog.ReadAsync(publisher.Template, ct).ConfigureAwait(false);
        if (catalog is null)
        {
            return ([], [], false);
        }

        using var document = JsonDocument.Parse(catalog.Body);
        var section = document.RootElement.GetProperty("presets");
        var lists = section.GetProperty("lists");
        var presets = lists.EnumerateArray().Select(preset => preset.Clone()).ToArray();
        var ids = presets.Select(preset => preset.GetProperty("id").GetString()!).ToArray();
        var only = section.GetProperty("only").GetBoolean();
        return (presets, ids, only);
    }
}
