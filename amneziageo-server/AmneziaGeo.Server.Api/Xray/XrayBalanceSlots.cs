using System.Globalization;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Assigns ordered Xray tags to marked outbounds.
/// </summary>
internal sealed class XrayBalanceSlots
{
    private const string SlotPrefix = XrayRouteBuilder.Prefix + "slot-";

    internal static string SlotTag(uint mark, int index) =>
        SlotPrefix + index.ToString("D3", CultureInfo.InvariantCulture) + "-" + mark.ToString("x8", CultureInfo.InvariantCulture);

    internal static bool MatchesMark(string tag, uint mark)
    {
        if (tag == XrayRouteBuilder.MarkTag(mark))
        {
            return true;
        }

        return tag.StartsWith(SlotPrefix, StringComparison.Ordinal)
            && tag.Length == SlotPrefix.Length + 12
            && int.TryParse(tag.AsSpan(SlotPrefix.Length, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            && tag == SlotTag(mark, index);
    }

    private readonly IReadOnlyList<OutboundConfig> _inventory;
    private readonly Dictionary<string, int> _weights = new(StringComparer.Ordinal);
    private int _width;

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayBalanceSlots(IReadOnlyList<OutboundConfig> inventory)
    {
        _inventory = inventory;
    }

    internal void Include(Balancer group)
    {
        if (group.Strategy == BalanceStrategy.Weighted)
        {
            foreach (var (name, value) in group.Weights)
            {
                var current = _weights.GetValueOrDefault(name);
                _weights[name] = Math.Max(value, current);
            }
        }

        if (group.Strategy is BalanceStrategy.RoundRobin or BalanceStrategy.Weighted)
        {
            var reserve = Math.Min(_inventory.Count, BalanceSettings.Default.MaxMembers);
            var positions = group.Strategy == BalanceStrategy.RoundRobin ? group.Members.Count : 1;
            var count = Math.Max(positions, reserve);
            _width = Math.Max(_width, count);
        }
    }

    internal IEnumerable<(uint Mark, int Count)> Reserve(IEnumerable<string> previous)
    {
        var retained = new Dictionary<uint, int>();
        foreach (var tag in previous)
        {
            if (tag.StartsWith(SlotPrefix, StringComparison.Ordinal) && tag.Length == SlotPrefix.Length + 12
                && uint.TryParse(tag.AsSpan(tag.Length - 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mark)
                && MatchesMark(tag, mark))
            {
                var count = retained.GetValueOrDefault(mark);
                retained[mark] = count + 1;
            }
        }

        foreach (var outbound in _inventory)
        {
            var weight = _weights.GetValueOrDefault(outbound.Name);
            var existing = retained.GetValueOrDefault(outbound.Mark);
            var desired = Math.Max(_width, weight);
            var count = Math.Max(existing, desired);
            if (count > 0)
            {
                yield return (outbound.Mark, count);
            }
        }
    }
}
