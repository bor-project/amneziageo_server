using System.Collections.Concurrent;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class DelegatedFiles
{
    private readonly AppDbContext _db;
    private readonly PersonalDeviceRegistry _devices;
    private readonly FederationStore _servers;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<DelegatedFiles> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public DelegatedFiles(
        AppDbContext db,
        PersonalDeviceRegistry devices,
        FederationStore servers,
        IServiceScopeFactory scopes,
        ILogger<DelegatedFiles> logger)
    {
        _db = db;
        _devices = devices;
        _servers = servers;
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>
    /// Получает файлы до открытия транзакции публикации.
    /// </summary>
    internal async Task<Snapshot?> FetchAsync(PersonalRequest request, CancellationToken ct)
    {
        var protocol = request.Protocol;
        var eligible = _db.PersonalProfiles.AsNoTracking().Where(p => p.Allowed && !p.Retiring && p.Provisioned
            && p.PendingAction == AssignmentAction.Keep && p.RemoteGrantId.HasValue
            && (protocol == null || p.Protocol == protocol));
        if (request.Download is { } file)
        {
            eligible = eligible.Where(p => p.Id == file.Profile && p.Generation == file.Generation);
        }

        if (!await eligible.AnyAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var access = await _devices.RequestAsync(
            request.Token,
            request.Hardware,
            request.Installation,
            request.Name,
            ct,
            request.Subscription,
            lookupOnly: true).ConfigureAwait(false);
        if (access.Status != AdmissionStatus.Allowed || access.DeviceId is not { } deviceId)
        {
            return null;
        }

        return await FetchForDeviceAsync(deviceId, eligible, ct).ConfigureAwait(false);
    }

    internal Task<Snapshot?> FetchHappAsync(Guid deviceId, CancellationToken ct)
    {
        var eligible = _db.PersonalProfiles.AsNoTracking().Where(p => p.Protocol == AccessProtocol.Xray
            && p.Allowed && !p.Retiring && p.Provisioned && p.PendingAction == AssignmentAction.Keep && p.RemoteGrantId.HasValue);
        return FetchForDeviceAsync(deviceId, eligible, ct);
    }

    private async Task<Snapshot?> FetchForDeviceAsync(
        Guid deviceId,
        IQueryable<PersonalProfileEntity> eligible,
        CancellationToken ct)
    {
        var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var unconfirmed = _db.AwaitingInitialTrafficLimits();
        var profiles = await eligible.Where(p => p.DeviceId == deviceId && p.ServerId != local
                && !unconfirmed.Any(profileId => profileId == p.Id))
            .ToArrayAsync(ct).ConfigureAwait(false);
        var files = new ConcurrentDictionary<Guid, Receipt>();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = TimeSpan.FromSeconds(5);
        budget.CancelAfter(deadline);
        var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 8 };
        var groups = profiles.GroupBy(p => p.ServerId);
        await Parallel.ForEachAsync(groups, options, ReadPeerAsync).ConfigureAwait(false);
        return new Snapshot(_servers, files);

        async ValueTask ReadPeerAsync(IGrouping<Guid, PersonalProfileEntity> group, CancellationToken token)
        {
            try
            {
                var scope = _scopes.CreateAsyncScope();
                await using var disposal = scope.ConfigureAwait(false);
                var services = scope.ServiceProvider;
                var servers = services.GetRequiredService<FederationStore>();
                var exchange = services.GetRequiredService<IPersonalExchange>();
                var peer = await servers.FindExchangeAsync(group.Key, budget.Token).ConfigureAwait(false);
                if (peer is null || !InterfaceGrants.Consumes(peer))
                {
                    return;
                }

                foreach (var profile in group)
                {
                    if (profile.RemoteGrantId is not { } grant)
                    {
                        continue;
                    }

                    var protocol = PanelTarget.Code(profile.Protocol);
                    var command = new DelegationRequest(
                        "file",
                        profile.Id,
                        profile.Generation,
                        protocol,
                        profile.InterfaceId,
                        grant);
                    var answer = await exchange.SendAsync(group.Key, command, budget.Token).ConfigureAwait(false);
                    if (answer is { Status: "ok", Body.Length: > 0 and <= 1048576, Name.Length: > 0 and <= 512 }
                        && !answer.Name.Any(char.IsControl))
                    {
                        var content = new PersonalFile(answer.Name, answer.Body) { Network = answer.Network };
                        files[profile.Id] = new Receipt(peer, profile, content);
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Delegated files unavailable on {ServerId}", group.Key);
            }
        }
    }

    internal sealed record Receipt(FederationExchangeState Peer, PersonalProfileEntity Profile, PersonalFile File);

    internal sealed class Snapshot
    {
        private readonly FederationStore _servers;
        private readonly IReadOnlyDictionary<Guid, Receipt> _files;

        /// <summary>
        /// ctor
        /// </summary>
        internal Snapshot(FederationStore servers, IReadOnlyDictionary<Guid, Receipt> files)
        {
            _servers = servers;
            _files = files;
        }

        internal async Task<PersonalFile?> ReadAsync(PersonalProfileEntity profile, CancellationToken ct)
        {
            if (!_files.TryGetValue(profile.Id, out var item) || item.Profile.Generation != profile.Generation
                || item.Profile.RemoteGrantId != profile.RemoteGrantId || item.Profile.BindingId != profile.BindingId || item.Profile.DeviceId != profile.DeviceId
                || item.Profile.ServerId != profile.ServerId || item.Profile.Protocol != profile.Protocol
                || item.Profile.InterfaceId != profile.InterfaceId)
            {
                return null;
            }

            var current = await PersonalExchange.CurrentAsync(_servers, item.Peer, ct).ConfigureAwait(false);
            return current ? item.File : null;
        }
    }
}
