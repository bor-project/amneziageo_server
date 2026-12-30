using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class DelegatedBindingsHost
{
    private readonly AppDbContext _db;
    private readonly IServiceProvider _services;
    private readonly DelegationGate _gate;
    private readonly FederationStore _servers;

    /// <summary>
    /// ctor
    /// </summary>
    public DelegatedBindingsHost(
        AppDbContext db,
        IServiceProvider services,
        DelegationGate gate,
        FederationStore servers)
    {
        _db = db;
        _services = services;
        _gate = gate;
        _servers = servers;
    }

    internal async Task<DelegationReply> ReadAsync(DelegatedProfileEntity profile, CancellationToken ct)
    {
        var source = _services.GetRequiredKeyedService<IPersonalFileSource>(profile.Protocol);
        var host = string.Empty;
        if (profile.Protocol == AccessProtocol.Awg)
        {
            var id = profile.InterfaceId;
            host = await _db.Configs.Where(row => row.Id.ToString() == id)
                .Select(row => row.Host).SingleAsync(ct).ConfigureAwait(false);
        }

        var file = await source.ReadDelegatedAsync(profile, host, ct).ConfigureAwait(false);
        return file is null ? new DelegationReply("pending") : new DelegationReply("ok", null, file.Name, file.Body) { Network = file.Network };
    }

    internal async Task ApplyAsync(DelegatedProfileEntity profile, CancellationToken ct)
    {
        if (profile.PendingAction == AssignmentAction.Keep)
        {
            return;
        }

        var strategy = _services.GetRequiredKeyedService<IPersonalProvisioner>(profile.Protocol);
        var suffix = profile.Id.ToString("N")[..12];
        var grant = new PersonalGrant(
            profile.Id,
            profile.DeviceId,
            profile.ServerId,
            profile.InterfaceId,
            profile.BindingId,
            "linked",
            suffix,
            null)
        {
            Delegated = true,
        };
        if (profile.PendingAction == AssignmentAction.Revoke)
        {
            await strategy.RevokeAsync(grant, ct).ConfigureAwait(false);
            await TrafficTransfer.SuspendAsync(_db, profile.Id, ct).ConfigureAwait(false);
            profile.BindingId = null;
            profile.Retiring = false;
            profile.Provisioned = false;
        }
        else
        {
            await strategy.EnsureAsync(grant, ct).ConfigureAwait(false);
            profile.Provisioned = true;
        }

        profile.PendingAction = AssignmentAction.Keep;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    internal Task CleanAsync(Guid id, CancellationToken ct) => _gate.RunAsync(async () =>
    {
        var profile = await _db.Set<DelegatedProfileEntity>().SingleAsync(p => p.Id == id, ct).ConfigureAwait(false);
        var peer = await _servers.FindExchangeAsync(profile.PeerId, ct).ConfigureAwait(false);
        var retained = peer?.PolicyLinkId == profile.LinkId && await _db.Set<InterfaceGrantEntity>().AnyAsync(
            grant => grant.Id == profile.GrantId && grant.PeerId == profile.PeerId && grant.LinkId == profile.LinkId, ct)
            .ConfigureAwait(false);
        if (profile.Allowed && !retained)
        {
            InterfaceGrants.Withdraw(profile);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (!profile.Allowed)
        {
            await ApplyAsync(profile, ct).ConfigureAwait(false);
        }
    }, ct);
}
