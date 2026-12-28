using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record PersonalFile(string Name, string Body)
{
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
