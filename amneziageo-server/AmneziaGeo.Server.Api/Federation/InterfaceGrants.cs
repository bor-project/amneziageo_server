using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record GrantView(
    DateTimeOffset PairedAt,
    string Revision,
    PanelInterface[] Interfaces,
    PanelTarget[] Selected,
    bool CanGrant,
    int PendingRevocations);

internal sealed record GrantEdit(DateTimeOffset PairedAt, string Revision, PanelTarget[] Selected);

internal sealed class InterfaceGrants
{
    private readonly AppDbContext _db;
    private readonly FederationStore _servers;
    private readonly PersonalPanelCatalog _catalog;
    private readonly LocalComponents _components;
    private readonly DelegationGate _gate;
    private readonly DelegationSignal _signal;
    private readonly FederationChanges? _changes;

    /// <summary>
    /// ctor
    /// </summary>
    public InterfaceGrants(
        AppDbContext db,
        FederationStore servers,
        PersonalPanelCatalog catalog,
        LocalComponents components,
        DelegationGate gate,
        DelegationSignal signal,
        FederationChanges? changes = null)
    {
        _db = db;
        _servers = servers;
        _catalog = catalog;
        _components = components;
        _gate = gate;
        _signal = signal;
        _changes = changes;
    }

    internal static bool Provides(FederationExchangeState peer) =>
        PersonalExchange.Active(peer) && peer.Policy.Roles.Any(role => role.Role == "amnezia" && role.SendCatalog);

    internal static bool Consumes(FederationExchangeState peer) =>
        PersonalExchange.Active(peer) && peer.Policy.Roles.Any(role => role.Role == "amnezia" && role.ReceiveCatalog);

    internal async Task<GrantView?> ReadAsync(Guid peerId, CancellationToken ct)
    {
        var peer = await _servers.FindExchangeAsync(peerId, ct).ConfigureAwait(false);
        if (!_components.Roles.Amnezia || peer?.PolicyLinkId is not { } link)
        {
            return null;
        }

        var rows = await _db.Set<InterfaceGrantEntity>().AsNoTracking()
            .Where(item => item.PeerId == peerId && item.LinkId == link)
            .OrderBy(item => item.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var canGrant = Provides(peer);
        var pending = await _db.Set<DelegatedProfileEntity>()
            .CountAsync(p => p.PeerId == peerId && p.LinkId == link && p.PendingAction == AssignmentAction.Revoke, ct)
            .ConfigureAwait(false);
        if (!canGrant && rows.Length == 0 && pending == 0)
        {
            return null;
        }

        var server = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var items = await _catalog.ReadLocalAsync(server, ct).ConfigureAwait(false);
        var interfaces = items.ToArray();
        var selected = rows.Select(row =>
        {
            var protocol = PanelTarget.Code(row.Protocol);
            return new PanelTarget(server, protocol, row.InterfaceId);
        }).ToArray();
        var state = new { link, peer.Policy.Revision, canGrant, rows, interfaces };
        var stamp = PanelRevision.Of(state);
        return new GrantView(peer.Peer.PairedUtc, stamp, interfaces, selected, canGrant, pending);
    }

    internal async Task SaveAsync(
        Guid peerId,
        GrantEdit edit,
        CancellationToken ct)
    {
        var changed = default(string);
        await _gate.RunAsync(() => _db.AloneAsync(SaveCoreAsync, ct), ct).ConfigureAwait(false);
        _signal.Wake();
        if (changed is not null)
        {
            _changes?.Selected(peerId, changed, "amnezia");
        }

        async Task SaveCoreAsync()
        {
            var view = await ReadAsync(peerId, ct).ConfigureAwait(false);
            if (view is null || view.PairedAt != edit.PairedAt || view.Revision != edit.Revision)
            {
                throw PanelFault.Changed();
            }

            var peer = await _servers.FindExchangeAsync(peerId, ct).ConfigureAwait(false);
            if (peer?.PolicyLinkId is not { } link || edit.Selected is not { Length: <= 512 })
            {
                throw PanelFault.Invalid();
            }

            var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
            var held = await _db.Set<InterfaceGrantEntity>().Where(g => g.PeerId == peerId && g.LinkId == link)
                .ToArrayAsync(ct).ConfigureAwait(false);
            var existing = held.ToDictionary(g => new AccessInterface(local, g.Protocol, g.InterfaceId));
            var available = view.Interfaces.Where(item => item.Available).Select(item => item.Target()).ToHashSet();
            var unique = new HashSet<AccessInterface>();
            foreach (var target in edit.Selected)
            {
                if (target is null || target.ServerId != local || target.Protocol is not ("awg" or "xray"))
                {
                    throw PanelFault.Invalid();
                }

                var endpoint = target.Target();
                if (!unique.Add(endpoint))
                {
                    throw PanelFault.Invalid();
                }

                if (existing.Remove(endpoint))
                {
                    continue;
                }

                if (!view.CanGrant || !available.Contains(endpoint))
                {
                    throw PanelFault.Invalid();
                }

                var grant = new InterfaceGrantEntity
                {
                    Id = Guid.NewGuid(),
                    PeerId = peerId,
                    LinkId = link,
                    Protocol = endpoint.Protocol,
                    InterfaceId = endpoint.InterfaceId,
                };
                _db.Set<InterfaceGrantEntity>().Add(grant);
            }

            var removed = existing.Values.Select(row => row.Id).ToArray();
            _db.Set<InterfaceGrantEntity>().RemoveRange(existing.Values);
            var withdrawals = await _db.Set<DelegatedProfileEntity>()
                .Where(p => p.PeerId == peerId && p.LinkId == link && p.Allowed && removed.Contains(p.GrantId))
                .ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var profile in withdrawals)
            {
                Withdraw(profile);
            }

            if (await _db.SaveChangesAsync(ct).ConfigureAwait(false) > 0)
            {
                changed = link;
            }
        }
    }

    internal static void Withdraw(DelegatedProfileEntity profile)
    {
        profile.Allowed = false;
        profile.Retiring = profile.BindingId is not null;
        profile.PendingAction = AssignmentAction.Revoke;
    }

    internal async Task<DelegatedInterface[]> ExportAsync(
        Guid peerId,
        string link,
        CancellationToken ct)
    {
        var rows = await _db.Set<InterfaceGrantEntity>().AsNoTracking()
            .Where(item => item.PeerId == peerId && item.LinkId == link)
            .OrderBy(item => item.Id).ToArrayAsync(ct).ConfigureAwait(false);
        if (rows.Length == 0)
        {
            return [];
        }

        var server = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var items = await _catalog.ReadLocalAsync(server, ct).ConfigureAwait(false);
        var local = items.ToDictionary(item => item.Target());
        return rows.Select(row =>
        {
            var target = new AccessInterface(server, row.Protocol, row.InterfaceId);
            var protocol = PanelTarget.Code(row.Protocol);
            local.TryGetValue(target, out var item);
            var name = item?.Name ?? row.InterfaceId;
            var transport = item?.Transport ?? string.Empty;
            var available = item?.Available == true;
            return new DelegatedInterface(row.Id, protocol, row.InterfaceId, name, transport, available);
        }).ToArray();
    }
}
