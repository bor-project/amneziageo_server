using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Api.Services;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record PersonalFile(string Name, string Body)
{
    internal RouteSet? Network { get; init; }
    internal ProfileRoutes? Routes { get; init; }

    public override string ToString() => nameof(PersonalFile);
}

internal interface IPersonalFileSource
{
    Task<PersonalFile?> ReadAsync(
        PersonalProfileEntity profile,
        string host,
        CancellationToken ct);

    Task<PersonalFile?> ReadDelegatedAsync(
        DelegatedProfileEntity profile,
        string host,
        CancellationToken ct);
}
