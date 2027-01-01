using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal interface IPersonalHappFileSource
{
    Task<HappFile> ReadHappAsync(
        PersonalProfileEntity profile,
        string host,
        string? hardware,
        bool activate,
        CancellationToken ct);
}

internal sealed record HappFile(PersonalFile? File, string? Error = null);
