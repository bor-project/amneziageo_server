using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Subscriptions;

public interface IPersonalSubscriptionSource
{
    Task<PersonalResponse> ReadAsync(
        PersonalRequest request,
        SubscriptionSettings settings,
        CancellationToken ct);
}

public enum PersonalDownloadKind
{
    Configuration,
    Routes,
    RoutingCatalog,
}

public sealed record PersonalDownload(Guid Profile, long Generation, string Revision)
{
    public PersonalDownloadKind Kind { get; init; }
}

public sealed record PersonalConfirmation(long Version, string ETag);

public sealed record PersonalRequest(
    Guid Subscription,
    string Host,
    string Token,
    string Hardware,
    string Installation,
    string? Name,
    PersonalDownload? Download,
    PersonalConfirmation? Confirmation)
{
    public bool Usage { get; init; }
    public AccessProtocol? Protocol { get; init; }

    public override string ToString() => nameof(PersonalRequest);
}

public sealed record PersonalResponse(int Status, string? Body = null)
{
    public override string ToString() => nameof(PersonalResponse);
}
