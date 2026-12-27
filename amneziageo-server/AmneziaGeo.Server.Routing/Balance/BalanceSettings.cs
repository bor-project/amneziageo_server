namespace AmneziaGeo.Server.Routing.Balance;

public sealed record BalanceSettings(int MaxMembers)
{
    public static BalanceSettings Default { get; } = new(16);
}
