namespace AmneziaGeo.Server.Api.Traffic;

internal interface IXrayTrafficLimits
{
    Task<bool> ApplyAsync(
        IReadOnlyDictionary<Guid, ProfileRate> limits,
        CancellationToken ct);
}

internal sealed record ProfileRate(bool Blocked, long Upload, long Download)
{
    internal static ProfileRate Unlimited { get; } = new(false, 0, 0);

    internal static long Minimum(long a, long b) => a == 0 ? b : b == 0 ? a : Math.Min(a, b);

    internal ProfileRate Combine(ProfileRate other)
    {
        var blocked = Blocked || other.Blocked;
        var up = Minimum(Upload, other.Upload);
        var down = Minimum(Download, other.Download);
        return new ProfileRate(blocked, up, down);
    }
}
