using System.Globalization;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record AdmissionTarget(
    long? TemplateId,
    long? ClientId = null,
    Guid? XrayId = null,
    Guid? PersonalId = null,
    bool Remote = false)
{
    internal bool IsTemplate => ClientId is null && XrayId is null && PersonalId is null;

    internal static async Task RequireRemoteReleaseAsync(
        AppDbContext db,
        IQueryable<PersonalOwnerEntity> owners,
        CancellationToken ct)
    {
        var outstanding = from owner in owners
                          join device in db.PersonalDevices on owner.Id equals device.OwnerId
                          join profile in db.PersonalProfiles on device.Id equals profile.DeviceId
                          where profile.RemoteGrantId != null
                          select profile.Id;
        if (await outstanding.AnyAsync(ct).ConfigureAwait(false))
        {
            throw PanelFault.RemoteRelease();
        }
    }

    internal string Key => ClientId?.ToString(CultureInfo.InvariantCulture) ?? XrayId!.Value.ToString("D");

    internal IQueryable<ProfileAdmissionEntity> Rules(AppDbContext db)
    {
        if (IsTemplate)
        {
            return ProfileAdmissionRules.Template(db, TemplateId);
        }

        if (PersonalId is { } profile)
        {
            return db.ProfileAdmissions.Where(row => row.PersonalId == profile);
        }

        return ClientId is { } peer
            ? db.ProfileAdmissions.Where(row => row.ClientId == peer)
            : db.ProfileAdmissions.Where(row => row.XrayId == XrayId);
    }

    internal ProfileAdmissionEntity NewRule()
    {
        return new ProfileAdmissionEntity
        {
            Id = Guid.NewGuid(),
            TemplateId = IsTemplate ? TemplateId : null,
            DefaultSlot = IsTemplate && TemplateId is null ? 1 : null,
            ClientId = PersonalId is null ? ClientId : null,
            XrayId = PersonalId is null ? XrayId : null,
            PersonalId = PersonalId
        };
    }

    internal static async Task<AdmissionTarget?> FindAsync(
        AppDbContext db,
        string kind,
        string id,
        CancellationToken ct)
    {
        if (kind == "template" && id == "default")
        {
            return new AdmissionTarget(TemplateId: null);
        }

        if (kind is "template" or "awg" &&
            long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0)
        {
            if (kind == "template")
            {
                return await db.Templates.AnyAsync(t => t.Id == number, ct).ConfigureAwait(false)
                    ? new AdmissionTarget(number) : null;
            }

            var peers = db.Clients.Where(row => row.Id == number);
            return await Peers(db, peers).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        }

        if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty)
        {
            return null;
        }

        if (kind == "xray")
        {
            var bindings = db.XrayConfigurations.Where(row => row.Id == guid);
            return await Bindings(db, bindings).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        }

        if (kind != "personal")
        {
            return null;
        }

        var local = ProfileAdmissionEntity.LocalServers(db);
        var profiles = from profile in db.PersonalProfiles
                       join device in db.PersonalDevices on profile.DeviceId equals device.Id
                       join owner in db.PersonalOwners on device.OwnerId equals owner.Id
                       where profile.Id == guid && profile.Allowed && !profile.Retiring
                       select new AdmissionTarget(owner.TemplateId, null, null, profile.Id, !local.Contains(profile.ServerId));
        return await profiles.SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    internal static IQueryable<AdmissionTarget> All(AppDbContext db, string kind) => kind switch
    {
        "awg" => Peers(db, db.Clients),
        "xray" => Bindings(db, db.XrayConfigurations),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static IQueryable<AdmissionTarget> Peers(AppDbContext db, IQueryable<ClientEntity> peers)
    {
        var profiles = Local(db, AccessProtocol.Awg);
        return from client in peers
               join member in profiles on client.Id.ToString() equals member.BindingId into memberships
               from member in memberships.DefaultIfEmpty()
               select new AdmissionTarget(member.Id != null ? member.TemplateId : client.TemplateId,
                   client.Id, null, member.Id, false);
    }

    private static IQueryable<AdmissionTarget> Bindings(
        AppDbContext db,
        IQueryable<XrayConfigurationEntity> bindings)
    {
        var profiles = Local(db, AccessProtocol.Xray);
        return from config in bindings
               join member in profiles on config.Id.ToString().ToLower() equals member.BindingId into memberships
               from member in memberships.DefaultIfEmpty()
               select new AdmissionTarget(member.TemplateId, null, config.Id, member.Id, false);
    }

    private sealed class LocalMember
    {
        public Guid? Id { get; init; }
        public string? BindingId { get; init; }
        public long? TemplateId { get; init; }
    }

    private static IQueryable<LocalMember> Local(AppDbContext db, AccessProtocol protocol)
    {
        var local = ProfileAdmissionEntity.LocalServers(db);
        return from profile in db.PersonalProfiles
               join device in db.PersonalDevices on profile.DeviceId equals device.Id
               join owner in db.PersonalOwners on device.OwnerId equals owner.Id
               where profile.Protocol == protocol && local.Contains(profile.ServerId) && profile.BindingId != null
               select new LocalMember { Id = profile.Id, BindingId = profile.BindingId, TemplateId = owner.TemplateId };
    }
}
