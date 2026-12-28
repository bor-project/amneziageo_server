using AmneziaGeo.Server.Awg.Config;

namespace AmneziaGeo.Server.Routing.Balance;

/// <summary>
/// Shapes the settings of a balancer have to take.
/// </summary>
public static class BalanceRules
{
    /// <summary>
    /// The longest name a balancer takes.
    /// </summary>
    public const int MaxNameLength = 32;

    public const int MaxWeight = 100;

    /// <summary>
    /// Returns why the settings of a balancer are unusable, or null when they hold.
    /// </summary>
    public static BalanceFault? Check(Balancer balancer, BalanceSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(balancer);

        return CheckName(balancer.Name)
            ?? CheckStrategy(balancer.Strategy)
            ?? CheckMembers(balancer.Members, settings ?? BalanceSettings.Default)
            ?? CheckWeights(balancer)
            ?? (Route.RouteRules.CheckDns(balancer.Dns, new Dictionary<string, IReadOnlyList<string>>()) is { } dns ? new BalanceFault(dns.Code, dns.Message) : null);
    }

    /// <summary>
    /// Returns why the name of a balancer is unusable, or null when it holds.
    /// </summary>
    public static BalanceFault? CheckName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameLength)
        {
            return new BalanceFault(
                "bad-balancer-name",
                $"the name is empty or longer than {MaxNameLength} characters");
        }

        return name.Any(char.IsControl)
            ? new BalanceFault("bad-balancer-name", "the name carries a character that is not printable")
            : null;
    }

    private static BalanceFault? CheckStrategy(string? strategy) =>
        BalanceStrategy.Known(strategy)
            ? null
            : new BalanceFault("bad-strategy", $"'{strategy}' is not a strategy a balancer takes");

    private static BalanceFault? CheckWeights(Balancer balancer)
    {
        if (balancer.Weights.Count == 0)
        {
            return null;
        }

        if (balancer.Strategy != BalanceStrategy.Weighted)
        {
            return new BalanceFault("unexpected-weights", "only weighted balancing takes member weights");
        }

        var names = balancer.Members.ToHashSet(StringComparer.Ordinal);
        foreach (var (member, weight) in balancer.Weights)
        {
            if (!names.Contains(member) || member.Any(InterfaceNames.Forbidden))
            {
                return new BalanceFault("bad-weight-member", "each weight must belong to a member");
            }

            if (weight is < 1 or > MaxWeight)
            {
                return new BalanceFault("bad-weight", $"member weights must be between 1 and {MaxWeight}");
            }
        }

        return null;
    }

    private static BalanceFault? CheckMembers(IReadOnlyList<string> members, BalanceSettings settings)
    {
        if (members.Count == 0)
        {
            return new BalanceFault("no-members", "the balancer names no outbound to pick from");
        }

        if (members.Count > settings.MaxMembers)
        {
            return new BalanceFault("too-many-members", $"a balancer picks from at most {settings.MaxMembers} outbounds");
        }

        if (members.Distinct(StringComparer.Ordinal).Count() != members.Count)
        {
            return new BalanceFault("same-member", "the balancer names one outbound twice");
        }

        return null;
    }
}
