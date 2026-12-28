using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Names;
using AmneziaGeo.Server.Routing.Outbound;

namespace AmneziaGeo.Server.Routing.Route;

/// <summary>
/// The marks that send the traffic of a rule out, and how one of them is picked.
/// </summary>
/// <param name="Strategy">How a mark is picked when the rule leaves through a balancer.</param>
/// <param name="Marks">The marks of the outbounds the traffic leaves through.</param>
public sealed record RouteExit(string Strategy, IReadOnlyList<uint> Marks)
{
    /// <summary>
    /// The way out of a rule that sends nothing anywhere.
    /// </summary>
    public static readonly RouteExit None = new(BalanceStrategy.Priority, []);

    /// <summary>
    /// The seed the addresses of the clients are spread with.
    /// </summary>
    public uint Seed { get; init; }

    private uint[]? Slots { get; init; }

    public IReadOnlyList<uint> Distribution => Slots ?? Marks;

    public uint ForClient(ReadOnlySpan<byte> key)
    {
        var hash = NameMarks.Hash(key, Seed);
        var slot = (int)(((ulong)hash * (uint)Distribution.Count) >> 32);
        return Distribution[slot];
    }

    public static RouteExit Distribute(Balancer group, IReadOnlyList<OutboundConfig> live)
    {
        var marks = live.Select(member => member.Mark).ToArray();
        var slots = group.Strategy switch
        {
            BalanceStrategy.Weighted => live.SelectMany(member =>
            {
                var count = group.WeightOf(member.Name);
                return Enumerable.Repeat(member.Mark, count);
            }).ToArray(),
            BalanceStrategy.ClientAffinity when live.Count < group.Members.Count => Affinity(group, live),
            _ => null,
        };
        return new RouteExit(group.Strategy, marks) { Seed = group.Seed, Slots = slots };
    }

    private static uint[] Affinity(Balancer group, IReadOnlyList<OutboundConfig> live)
    {
        var available = live.ToDictionary(member => member.Name, member => member.Mark, StringComparer.Ordinal);
        var slots = new uint[group.Members.Count];
        var next = live[0].Mark;
        for (var index = slots.Length - 1; index >= 0; index--)
        {
            if (available.TryGetValue(group.Members[index], out var mark))
            {
                next = mark;
            }
            slots[index] = next;
        }
        return slots;
    }

    /// <summary>
    /// The mark the traffic carries when there is one to carry.
    /// </summary>
    public uint Mark => Marks.Count > 0 ? Marks[0] : 0;

    /// <summary>
    /// Tells whether the traffic is spread over more than one outbound.
    /// </summary>
    public bool IsSpread => Marks.Count > 1 && BalanceStrategy.Spreads(Strategy);

    /// <summary>
    /// Returns the way out through a single outbound.
    /// </summary>
    public static RouteExit One(uint mark) => new(BalanceStrategy.Priority, [mark]);
}
