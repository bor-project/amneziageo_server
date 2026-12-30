using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class AdoptionAdmission
{
    private readonly Dictionary<long, ProfileAdmissionEntity> _templates;
    private readonly Dictionary<long, ProfileAdmissionEntity> _peers;
    private readonly Dictionary<Guid, ProfileAdmissionEntity> _bindings;
    private readonly ProfileAdmissionEntity? _destination;

    internal string Stamp { get; }

    /// <summary>
    /// ctor
    /// </summary>
    private AdoptionAdmission(ProfileAdmissionEntity[] rules, long? destination)
    {
        _templates = rules.Where(row => row.TemplateId != null || row.DefaultSlot != null)
            .ToDictionary(row => row.TemplateId ?? 0L);
        _peers = rules.Where(row => row.ClientId.HasValue).ToDictionary(row => row.ClientId!.Value);
        _bindings = rules.Where(row => row.XrayId.HasValue).ToDictionary(row => row.XrayId!.Value);
        var key = destination ?? 0L;
        _destination = _templates.GetValueOrDefault(key);
        var versions = rules.Select(row => new { row.Id, row.Revision }).ToArray();
        Stamp = PanelRevision.Of(versions);
    }

    internal static async Task<AdoptionAdmission> ReadAsync(
        AppDbContext db,
        AdoptionSource[] sources,
        long? destination,
        CancellationToken ct)
    {
        var peers = sources.Where(row => row.Peer != null).Select(row => row.Peer!.Id).ToArray();
        var bindings = sources.Where(row => row.Link != null).Select(row => row.Link!.Id).ToArray();
        var templates = sources.Select(row => row.Peer?.TemplateId).Append(destination)
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
        var rules = await db.ProfileAdmissions.AsNoTracking().Where(row => row.DefaultSlot != null ||
            row.TemplateId.HasValue && templates.Contains(row.TemplateId.Value) ||
            row.ClientId.HasValue && peers.Contains(row.ClientId.Value) ||
            row.XrayId.HasValue && bindings.Contains(row.XrayId.Value))
            .OrderBy(row => row.Id).ToArrayAsync(ct).ConfigureAwait(false);
        return new AdoptionAdmission(rules, destination);
    }

    internal void Transfer(AppDbContext db, AdoptionSource source, Guid profileId)
    {
        var key = source.Peer?.TemplateId ?? 0L;
        var origin = _templates.GetValueOrDefault(key);
        var current = source.Peer is { } peer
            ? _peers.GetValueOrDefault(peer.Id)
            : _bindings.GetValueOrDefault(source.Link!.Id);
        var keepBind = origin?.BindDevice == true && _destination?.BindDevice != true;
        var keepOnly = origin?.AmneziaGeoOnly == true && _destination?.AmneziaGeoOnly != true;
        if (current is null && !keepBind && !keepOnly)
        {
            return;
        }

        var rule = current ?? new ProfileAdmissionEntity { Id = Guid.NewGuid() };
        if (keepBind)
        {
            rule.BindDevice ??= true;
        }
        if (keepOnly)
        {
            rule.AmneziaGeoOnly ??= true;
        }

        var bind = rule.BindDevice ?? _destination?.BindDevice ?? false;
        var only = rule.AmneziaGeoOnly ?? _destination?.AmneziaGeoOnly ?? false;
        var flags = (bind ? 1 : 0) | (only ? 2 : 0);
        if (flags != rule.ActiveFlags)
        {
            rule.ActiveFlags = 0;
            rule.ProtectedSecret = null;
        }

        rule.ClientId = null;
        rule.XrayId = null;
        rule.XrayDeviceHash = null;
        rule.PersonalId = profileId;
        rule.Revision = Guid.NewGuid();
        var entry = db.Entry(rule);
        entry.State = current is null ? EntityState.Added : EntityState.Modified;
    }
}
