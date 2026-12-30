using System.Globalization;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Traffic;

internal sealed record TrafficLimitSnapshot(
    IReadOnlyDictionary<long, ProfileRate> Awg,
    IReadOnlyDictionary<Guid, ProfileRate> Xray,
    IReadOnlyList<(MeterBinding Binding, ProfileTrafficEntity Account, TrafficCommand Command)> Selected)
{
    internal static async Task<TrafficLimitSnapshot> ReadAsync(
        AppDbContext db,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var today = TrafficHistory.Day(now);
        var accounts = await db.Set<ProfileTrafficEntity>().AsNoTracking()
            .Where(a => a.Plan != "").ToDictionaryAsync(a => a.Id, ct).ConfigureAwait(false);
        var awgLimits = new Dictionary<long, ProfileRate>();
        var xrayLimits = new Dictionary<Guid, ProfileRate>();
        var selected = new List<(MeterBinding Binding, ProfileTrafficEntity Account, TrafficCommand Command)>();
        if (accounts.Count > 0)
        {
            var bindings = await MeterBindings.ListAsync(db, ct).ConfigureAwait(false);
            var ids = accounts.Keys.ToArray();
            var first = today - 31;
            var rows = await db.Set<ProfileDayEntity>().AsNoTracking()
                .Where(d => d.Day >= first && ids.Contains(d.ProfileId)).ToArrayAsync(ct).ConfigureAwait(false);
            var days = rows.ToLookup(r => r.ProfileId);

            foreach (var binding in bindings)
            {
                if (!accounts.TryGetValue(binding.ProfileId, out var account))
                {
                    continue;
                }

                var command = TrafficCommand.Read(account.Plan);
                if (command is null || !command.Valid())
                {
                    throw new InvalidDataException("Invalid traffic plan");
                }
                if (!command.Suspended)
                {
                    selected.Add((binding, account, command));
                }
                if (command.Slices.Length == 0)
                {
                    continue;
                }
                var rate = command.Effective(today, days[account.Id]);
                if (binding.Protocol == AccessProtocol.Awg)
                {
                    var peer = long.Parse(binding.BindingId, CultureInfo.InvariantCulture);
                    awgLimits.Add(peer, rate);
                }
                else
                {
                    var id = Guid.Parse(binding.BindingId);
                    xrayLimits.Add(id, rate);
                }
            }
        }

        return new TrafficLimitSnapshot(awgLimits, xrayLimits, selected);
    }
}
