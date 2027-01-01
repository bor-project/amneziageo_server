using AmneziaGeo.Server.Core.Panel;

namespace AmneziaGeo.Server.Subscriptions;

public interface IPersonalHappSource
{
    Task<PersonalHappResponse> ReadAsync(
        PersonalHappRequest request,
        SubscriptionSettings settings,
        CancellationToken ct);
}

public sealed record PersonalHappRequest(
    Guid Subscription,
    string Ticket,
    Uri Origin,
    string? Hardware,
    bool Activate)
{
    public override string ToString() => nameof(PersonalHappRequest);
}

public sealed record PersonalHappResponse(
    int Status,
    IReadOnlyList<string>? Links = null,
    HappRouting? Routing = null,
    string? Title = null,
    string? Error = null)
{
    public override string ToString() => nameof(PersonalHappResponse);
}
