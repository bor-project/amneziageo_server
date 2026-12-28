using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class PersonalReceiver : IPersonalReceiver
{
    private readonly AppDbContext _db;
    private readonly FederationStore _servers;
    private readonly InterfaceGrants _grants;
    private readonly LocalComponents _components;
    private readonly DelegationGate _gate;
    private readonly DelegatedBindingsHost _host;
    private readonly ILogger<PersonalReceiver> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalReceiver(
        AppDbContext db,
        FederationStore servers,
        InterfaceGrants grants,
        LocalComponents components,
        DelegationGate gate,
        DelegatedBindingsHost host,
        ILogger<PersonalReceiver> logger)
    {
        _db = db;
        _servers = servers;
        _grants = grants;
        _components = components;
        _gate = gate;
        _host = host;
        _logger = logger;
    }

    public async Task<DelegationReply?> ReceiveAsync(
        Guid peerId,
        string linkId,
        DelegationRequest request,
        CancellationToken ct)
    {
        var result = default(DelegationReply);
        try
        {
            await _gate.RunAsync(ProcessAsync, ct).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Delegated profile operation failed for {PeerId}", peerId);
            return new DelegationReply("pending");
        }

        async Task ProcessAsync()
        {
            result = await DispatchAsync(peerId, linkId, request, ct).ConfigureAwait(false);
        }
    }

    private async Task<DelegationReply?> DispatchAsync(
        Guid peerId,
        string linkId,
        DelegationRequest request,
        CancellationToken ct)
    {
        var peer = await _servers.FindExchangeAsync(peerId, ct).ConfigureAwait(false);
        if (peer?.Credentials?.LinkId != linkId || !PersonalExchange.Active(peer))
        {
            return null;
        }

        var revoke = request.Action == "revoke";
        if (!revoke && (!_components.Roles.Amnezia || !InterfaceGrants.Provides(peer)))
        {
            return null;
        }

        if (request.Action == "catalog")
        {
            var entries = await _grants.ExportAsync(peerId, linkId, ct).ConfigureAwait(false);
            return new DelegationReply("ok", entries);
        }

        if (request.Action is not ("file" or "traffic" or "create" or "update" or "revoke")
            || request.Profile == Guid.Empty || request.Generation < 1
            || request.Protocol is not ("awg" or "xray") || request.InterfaceId is not { Length: > 0 and <= 36 }
            || request.Grant is not { } grant || grant == Guid.Empty)
        {
            return null;
        }

        var protocol = request.Protocol == "awg" ? AccessProtocol.Awg : AccessProtocol.Xray;
        var profile = await _db.Set<DelegatedProfileEntity>().SingleOrDefaultAsync(
            row => row.PeerId == peerId && row.LinkId == linkId && row.OriginId == request.Profile, ct)
            .ConfigureAwait(false);
        if (profile is not null && (profile.Protocol != protocol || profile.InterfaceId != request.InterfaceId
            || profile.Generation > request.Generation
            || profile.GrantId != grant && (profile.Allowed || profile.Retiring || profile.Generation >= request.Generation)))
        {
            return null;
        }

        if (request.Action is "file" or "traffic")
        {
            if (profile is not { Allowed: true, Provisioned: true, PendingAction: AssignmentAction.Keep }
                || profile.Generation != request.Generation)
            {
                return null;
            }

            if (request.Action == "traffic")
            {
                if (request.Traffic is not { } pull)
                {
                    return null;
                }
                return await TrafficTransfer.ProvideAsync(_db, profile, pull, ct).ConfigureAwait(false);
            }
            return await _host.ReadAsync(profile, ct).ConfigureAwait(false);
        }

        if (profile is null && revoke)
        {
            var prior = await PreviousAsync(peerId, linkId, request, ct).ConfigureAwait(false);
            if (prior is not null)
            {
                return prior;
            }
        }

        if (!revoke || profile is null)
        {
            var entries = await _grants.ExportAsync(peerId, linkId, ct).ConfigureAwait(false);
            var offered = entries.SingleOrDefault(item => item.Grant == grant
                && item.Protocol == request.Protocol && item.InterfaceId == request.InterfaceId);
            if (offered is null || !revoke && !offered.Available)
            {
                return null;
            }
        }

        if (profile is null)
        {
            if (request.Action == "update")
            {
                return null;
            }

            var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
            profile = new DelegatedProfileEntity
            {
                Id = Guid.NewGuid(),
                DeviceId = Guid.NewGuid(),
                ServerId = local,
                OriginId = request.Profile,
                GrantId = grant,
                PeerId = peerId,
                LinkId = linkId,
                Protocol = protocol,
                InterfaceId = request.InterfaceId,
            };
            _db.Set<DelegatedProfileEntity>().Add(profile);
        }

        return await ApplyAsync(profile, request, grant, ct).ConfigureAwait(false);
    }

    private async Task<DelegationReply?> PreviousAsync(
        Guid peerId,
        string linkId,
        DelegationRequest request,
        CancellationToken ct)
    {
        var outstanding = await _db.Set<DelegatedProfileEntity>()
            .AnyAsync(row => row.PeerId == peerId && row.OriginId == request.Profile && row.LinkId != linkId
                && row.GrantId == request.Grant && (row.Allowed || row.Provisioned || row.Retiring
                    || row.PendingAction != AssignmentAction.Keep), ct).ConfigureAwait(false);
        if (outstanding)
        {
            return new DelegationReply("pending");
        }

        var issued = await _db.Set<InterfaceGrantEntity>()
            .AnyAsync(row => row.PeerId == peerId && row.Id == request.Grant, ct).ConfigureAwait(false);
        return issued ? null : new DelegationReply("ok");
    }

    private async Task<DelegationReply?> ApplyAsync(
        DelegatedProfileEntity profile,
        DelegationRequest request,
        Guid grant,
        CancellationToken ct)
    {
        var revoke = request.Action == "revoke";
        if (profile.Generation == request.Generation)
        {
            if (profile.Allowed == revoke)
            {
                return null;
            }
        }
        else
        {
            if (profile.PendingAction == AssignmentAction.Revoke && !revoke)
            {
                await _host.ApplyAsync(profile, ct).ConfigureAwait(false);
            }

            if (request.Action == "update" && !profile.Provisioned)
            {
                return null;
            }

            profile.Generation = request.Generation;
            profile.GrantId = grant;
            if (revoke)
            {
                InterfaceGrants.Withdraw(profile);
            }
            else
            {
                profile.Allowed = true;
                profile.PendingAction = profile.Provisioned ? AssignmentAction.Update : AssignmentAction.Create;
                if (profile.Protocol == AccessProtocol.Xray && profile.BindingId is null)
                {
                    var binding = Guid.NewGuid();
                    profile.BindingId = binding.ToString("D");
                }
            }

            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        await _host.ApplyAsync(profile, ct).ConfigureAwait(false);
        return new DelegationReply("ok");
    }
}
