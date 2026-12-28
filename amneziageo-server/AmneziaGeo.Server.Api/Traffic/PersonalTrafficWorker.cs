using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Traffic;

internal sealed class PersonalTrafficWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<PersonalTrafficWorker> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalTrafficWorker(
        IServiceScopeFactory scopes,
        TimeProvider clock,
        ILogger<PersonalTrafficWorker> logger)
    {
        _scopes = scopes;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cadence = TimeSpan.FromSeconds(2);
        using var timer = new PeriodicTimer(cadence, _clock);
        do
        {
            try
            {
                await CollectAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Personal traffic synchronisation failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    internal async Task CollectAsync(CancellationToken ct)
    {
        var scope = _scopes.CreateAsyncScope();
        await using var release = scope.ConfigureAwait(false);
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var meters = services.GetRequiredService<PersonalTrafficMeters>();
        var readings = await meters.ReadAsync(ct).ConfigureAwait(false);
        if (readings.Count > 0)
        {
            await db.AloneAsync(() => TrafficCollection.RecordAsync(db, readings, ct), ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }

        var now = _clock.GetUtcNow();
        await TrafficCoordinator.PrepareAsync(db, now, ct).ConfigureAwait(false);
        var awg = services.GetRequiredService<ClientMeter>();
        var xray = services.GetRequiredService<IXrayTrafficLimits>();
        await ApplyAsync(db, awg, xray, now, ct).ConfigureAwait(false);
    }

    private static async Task ApplyAsync(
        AppDbContext db,
        ClientMeter awg,
        IXrayTrafficLimits xray,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var snapshot = await TrafficLimitSnapshot.ReadAsync(db, now, ct).ConfigureAwait(false);
        var appliedAwg = await awg.ApplyPersonalAsync(snapshot.Awg, ct).ConfigureAwait(false);
        var appliedXray = await xray.ApplyAsync(snapshot.Xray, ct).ConfigureAwait(false);
        foreach (var (binding, account, command) in snapshot.Selected)
        {
            var applied = binding.Protocol == AccessProtocol.Awg ? appliedAwg : appliedXray;
            var error = applied ? string.Empty : "apply";
            if (account.Error == error && (!applied || account.Applied == command.Sequence))
            {
                continue;
            }

            await db.AloneAsync(async () =>
            {
                var id = account.Id;
                var sequence = applied ? command.Sequence : account.Applied;
                var accepted = await db.Set<ProfileTrafficEntity>()
                    .Where(a => a.Id == id && a.Plan == account.Plan)
                    .ExecuteUpdateAsync(set => set.SetProperty(a => a.Applied, sequence)
                        .SetProperty(a => a.Error, error), ct).ConfigureAwait(false);
                if (accepted > 0 && applied && account.OwnerId != Guid.Empty)
                {
                    await db.Set<TrafficGrantEntity>()
                        .Where(g => g.ProfileId == id && g.OwnerId == account.OwnerId && g.Sequence == sequence)
                        .ExecuteUpdateAsync(set => set.SetProperty(g => g.Acknowledged, sequence)
                            .SetProperty(g => g.Confirmed, account.Plan), ct).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
        }
    }
}
