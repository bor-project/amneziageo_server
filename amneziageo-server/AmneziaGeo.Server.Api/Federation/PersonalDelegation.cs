using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class PersonalDelegation : IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly DelegationCatalog _catalog;
    private readonly ILogger<PersonalDelegation> _logger;
    private readonly SemaphoreSlim _cycle = new(1, 1);

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalDelegation(
        IServiceScopeFactory scopes,
        DelegationCatalog catalog,
        ILogger<PersonalDelegation> logger)
    {
        _scopes = scopes;
        _catalog = catalog;
        _logger = logger;
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        await _cycle.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var services = scope.ServiceProvider;
            var servers = services.GetRequiredService<FederationStore>();
            var db = services.GetRequiredService<AppDbContext>();
            var components = services.GetRequiredService<LocalComponents>();
            var peers = await servers.ListExchangeAsync(ct).ConfigureAwait(false);
            var providers = peers.Where(p => p.PolicyLinkId is not null)
                .Select(p => p.PolicyLinkId!).ToArray();
            var grants = db.Set<InterfaceGrantEntity>();
            var cleanup = await db.Set<DelegatedProfileEntity>()
                .Where(p => p.PendingAction == AssignmentAction.Revoke || p.Allowed && (!providers.Contains(p.LinkId)
                    || !grants.Any(g => g.Id == p.GrantId && g.PeerId == p.PeerId && g.LinkId == p.LinkId)))
                .Select(p => p.Id).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var id in cleanup)
            {
                await CleanAsync(id, ct).ConfigureAwait(false);
            }

            var pending = await db.PersonalProfiles.AsNoTracking().Where(p => p.PendingAction == AssignmentAction.Revoke
                    || p.Retiring || p.RemoteGrantId.HasValue)
                .Select(p => p.ServerId).Distinct().ToArrayAsync(ct).ConfigureAwait(false);
            var targets = peers.Where(peer => PersonalExchange.Active(peer)
                && (components.Roles.Amnezia && InterfaceGrants.Consumes(peer) || pending.Contains(peer.Peer.Id)));
            var options = new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 };
            await Parallel.ForEachAsync(targets, options, VisitAsync).ConfigureAwait(false);
        }
        finally
        {
            _cycle.Release();
        }
    }

    private async Task CleanAsync(Guid id, CancellationToken ct)
    {
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var host = scope.ServiceProvider.GetRequiredService<DelegatedBindingsHost>();
            await host.CleanAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Delegated revocation pending for {ProfileId}", id);
        }
    }

    private async ValueTask VisitAsync(FederationExchangeState peer, CancellationToken ct)
    {
        var server = peer.Peer.Id;
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AppDbContext>();
            var components = services.GetRequiredService<LocalComponents>();
            var snapshot = default(DelegationSnapshot);
            if (components.Roles.Amnezia && InterfaceGrants.Consumes(peer))
            {
                var exchange = services.GetRequiredService<IPersonalExchange>();
                var request = new DelegationRequest("catalog");
                var reply = await exchange.SendAsync(server, request, ct).ConfigureAwait(false);
                snapshot = _catalog.Store(peer, reply);
            }

            var profiles = await db.PersonalProfiles.AsNoTracking()
                .Where(row => row.ServerId == server && (row.Allowed || row.PendingAction == AssignmentAction.Revoke))
                .OrderByDescending(row => row.PendingAction == AssignmentAction.Revoke || row.Retiring)
                .ThenBy(row => row.Id).ToArrayAsync(ct).ConfigureAwait(false);
            foreach (var row in profiles)
            {
                if (row.PendingAction == AssignmentAction.Keep)
                {
                    var target = new AccessInterface(server, row.Protocol, row.InterfaceId);
                    if (snapshot is null || snapshot.Entries.GetValueOrDefault(target)?.Grant == row.RemoteGrantId)
                    {
                        continue;
                    }
                }

                if (snapshot is null && row.Allowed && !row.Retiring)
                {
                    continue;
                }

                try
                {
                    var attempt = _scopes.CreateAsyncScope();
                    await using var endAttempt = attempt.ConfigureAwait(false);
                    var queue = attempt.ServiceProvider.GetRequiredService<DelegationQueue>();
                    var answered = await queue.SendAsync(row.Id, peer, snapshot, ct).ConfigureAwait(false);
                    if (!answered && snapshot is null)
                    {
                        break;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Delegation pending for {ProfileId}", row.Id);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _catalog.Offline(server);
            _logger.LogWarning(ex, "Personal assignments pending on {ServerId}", server);
        }
    }

    public void Dispose() => _cycle.Dispose();
}

internal sealed class DelegationWorker : BackgroundService
{
    private readonly PersonalDelegation _service;
    private readonly DelegationSignal _signal;
    private readonly ILogger<DelegationWorker> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public DelegationWorker(
        PersonalDelegation service,
        DelegationSignal signal,
        ILogger<DelegationWorker> logger)
    {
        _service = service;
        _signal = signal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMinutes(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _service.RunAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not reconcile delegated assignments");
            }

            await _signal.WaitAsync(interval, stoppingToken).ConfigureAwait(false);
        }
    }
}
