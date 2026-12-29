using System.Globalization;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal static class ProfileSettingsPanel
{
    private sealed record Target(IClientSettingsRow Row, string Protocol)
    {
        internal ProfileSettings Read() => ProfileSettings.Read(Row.ClientSettingsJson, Protocol);
    }

    internal static void MapProfileSettings(this RouteGroupBuilder group)
    {
        const string path = "/profile-settings/{kind}/{id}";
        var limit = new RequestSizeLimitAttribute(4096);
        group.MapGet(path, ReadAsync);
        group.MapPut(path, SaveAsync).WithMetadata(limit).NotifyPeers("amnezia", "subscriptions");
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context,
        AppDbContext db,
        string kind,
        string id,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var target = await FindAsync(db, kind, id, ct).ConfigureAwait(false);
        var settings = target.Read();
        return Results.Ok(settings);
    }

    private static async Task<IResult> SaveAsync(
        AppDbContext db,
        SubscriptionChanges changes,
        string kind,
        string id,
        ProfileSettings draft,
        CancellationToken ct)
    {
        var saved = await db.AloneAsync(ApplyAsync, ct).ConfigureAwait(false);
        if (saved.Revision != draft.Revision)
        {
            changes.Published();
        }

        return Results.Ok(saved);

        async Task<ProfileSettings> ApplyAsync()
        {
            var target = await FindAsync(db, kind, id, ct).ConfigureAwait(false);
            if (!draft.ValidFor(target.Protocol))
            {
                throw PanelFault.Invalid();
            }

            var current = target.Read();
            if (draft.Revision != current.Revision)
            {
                throw PanelFault.Changed();
            }

            var next = current.Next(draft.Sections);
            if (next != current)
            {
                target.Row.ClientSettingsJson = next.Encode();
                if (target.Row is PersonalProfileEntity profile)
                {
                    var device = await db.PersonalDevices.SingleAsync(d => d.Id == profile.DeviceId, ct).ConfigureAwait(false);
                    device.PublishedHash = null;
                }

                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            return next;
        }
    }

    private static async Task<Target> FindAsync(
        AppDbContext db,
        string kind,
        string id,
        CancellationToken ct)
    {
        if (kind == "awg" && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            var member = await PersonalAwgBindings.Independent(db).SingleOrDefaultAsync(row => row.Id == number, ct)
                .ConfigureAwait(false) ?? throw PanelFault.Missing();
            return new Target(member, kind);
        }

        if (!Guid.TryParseExact(id, "D", out var key))
        {
            throw PanelFault.Missing();
        }

        if (kind == "xray")
        {
            var member = await PersonalXrayBindings.IndependentConfigurations(db)
                .SingleOrDefaultAsync(row => row.Id == key && row.Ready && db.XrayInterfaces.Any(item =>
                    item.Id == row.InterfaceId && item.Managed && item.PanelId == row.Client.PanelId), ct)
                .ConfigureAwait(false) ?? throw PanelFault.Missing();
            return new Target(member, kind);
        }

        if (kind == "personal")
        {
            var profile = await db.PersonalProfiles
                .SingleOrDefaultAsync(row => row.Id == key && row.Allowed && !row.Retiring, ct)
                .ConfigureAwait(false) ?? throw PanelFault.Missing();
            var protocol = PanelTarget.Code(profile.Protocol);
            return new Target(profile, protocol);
        }

        throw PanelFault.Missing();
    }
}
