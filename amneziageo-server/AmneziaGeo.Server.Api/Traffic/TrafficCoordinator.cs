using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Traffic;

internal sealed record PeerWork(Guid OwnerId, PersonalProfileEntity Profile, TrafficPull Pull);

internal static class TrafficCoordinator
{
    internal static async Task PrepareAsync(
        AppDbContext db,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var owners = await db.Set<PersonalLimitEntity>().Select(r => r.OwnerId)
            .Union(from p in db.PersonalProfiles
                   join d in db.PersonalDevices on p.DeviceId equals d.Id
                   where p.RemoteGrantId != null && p.Provisioned && p.Allowed && !p.Retiring
                       && !db.Set<TrafficGrantEntity>().Any(g => g.ProfileId == p.Id && g.OwnerId == d.OwnerId)
                   select d.OwnerId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var owner in owners)
        {
            await db.AloneAsync(() => PrepareOwnerAsync(db, owner, now, ct), ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }
    }

    private static async Task PrepareOwnerAsync(
        AppDbContext db,
        Guid ownerId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!await db.PersonalOwners.AnyAsync(o => o.Id == ownerId, ct).ConfigureAwait(false))
        {
            return;
        }
        var earliest = now.AddDays(-32);
        var first = TrafficHistory.Day(earliest);
        var history = await TrafficHistory.ReadAsync(db, ownerId, now, ct, first).ConfigureAwait(false);
        var grants = await db.Set<TrafficGrantEntity>().Where(g => g.OwnerId == ownerId)
            .ToDictionaryAsync(g => g.ProfileId, ct).ConfigureAwait(false);
        var active = history.Targets.Where(t => t.Current).ToArray();
        foreach (var target in active)
        {
            var id = target.Account.Id;
            if (!grants.ContainsKey(id))
            {
                var created = new TrafficGrantEntity { ProfileId = id, OwnerId = ownerId };
                grants.Add(id, created);
                db.Set<TrafficGrantEntity>().Add(created);
            }
        }

        TrafficDistribution.Allocate(history, grants);
        foreach (var target in history.Targets)
        {
            var account = target.Account;
            if (target.Profile?.RemoteGrantId is not null || !grants.TryGetValue(account.Id, out var grant)
                || grant.Sequence == 0 || account.Plan == grant.Command)
            {
                continue;
            }

            if (!target.Current)
            {
                if (grant.Command.Length == 0 && account.Plan.Length > 0)
                {
                    db.Attach(account);
                    TrafficCommand.Suspend(account);
                }
                continue;
            }

            var found = await db.Set<ProfileTrafficEntity>().AnyAsync(a => a.Id == account.Id, ct).ConfigureAwait(false);
            if (found)
            {
                db.Attach(account);
            }
            else
            {
                db.Add(account);
            }
            account.Plan = grant.Command;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<PeerWork[]> RequestsAsync(
        AppDbContext db,
        CancellationToken ct)
    {
        var requests = await (from g in db.Set<TrafficGrantEntity>().AsNoTracking()
                              join p in db.PersonalProfiles.AsNoTracking() on g.ProfileId equals p.Id
                              where p.RemoteGrantId != null && p.Allowed && p.Provisioned && !p.Retiring
                                  && (g.Sequence == 0 || g.Command != "")
                              select new { Grant = g, Profile = p }).ToArrayAsync(ct).ConfigureAwait(false);
        return requests.Select(x =>
        {
            var command = TrafficCommand.Read(x.Grant.Command);
            var first = checked((int)x.Grant.Report);
            var pull = new TrafficPull(first, command);
            return new PeerWork(x.Grant.OwnerId, x.Profile, pull);
        }).ToArray();
    }
}

internal sealed class TrafficExchangeWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<TrafficExchangeWorker> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public TrafficExchangeWorker(
        IServiceScopeFactory scopes,
        TimeProvider clock,
        ILogger<TrafficExchangeWorker> logger)
    {
        _scopes = scopes;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(10);
        using var timer = new PeriodicTimer(interval, _clock);
        do
        {
            try
            {
                var scope = _scopes.CreateAsyncScope();
                await using var release = scope.ConfigureAwait(false);
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var requests = await TrafficCoordinator.RequestsAsync(db, stoppingToken).ConfigureAwait(false);
                var options = new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = 6 };
                await Parallel.ForEachAsync(requests, options, ExchangeAsync).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Traffic exchange failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async ValueTask ExchangeAsync(PeerWork item, CancellationToken ct)
    {
        var profile = item.Profile;
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var release = scope.ConfigureAwait(false);
            var services = scope.ServiceProvider;
            var servers = services.GetRequiredService<FederationStore>();
            var peer = await servers.FindExchangeAsync(profile.ServerId, ct).ConfigureAwait(false);
            if (peer is null || !InterfaceGrants.Consumes(peer))
            {
                return;
            }

            var exchange = services.GetRequiredService<IPersonalExchange>();
            var protocol = PanelTarget.Code(profile.Protocol);
            var request = new DelegationRequest(
                "traffic", profile.Id, profile.Generation, protocol, profile.InterfaceId, profile.RemoteGrantId)
            {
                Traffic = item.Pull
            };
            var answer = await exchange.SendAsync(profile.ServerId, request, ct).ConfigureAwait(false);
            if (answer is not { Status: "ok", Traffic: { } report })
            {
                return;
            }
            var db = services.GetRequiredService<AppDbContext>();
            var now = _clock.GetUtcNow();
            await TrafficTransfer.ImportAsync(db, item.OwnerId, profile, report, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to fetch traffic from {Server}", profile.ServerId);
        }
    }
}
