using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal static class FederationReplicaFeedEndpoints
{
    internal static IEndpointRouteBuilder MapFederationReplicaFeeds(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/federation");
        group.MapGet("/subscriptions/{token}", WriteSubscriptionAsync);
        group.MapGet("/configs/{token}", WriteOneConfigAsync);
        group.MapGet("/configs/{token}/{memberId:long}", WriteMemberConfigAsync);

        return routes;
    }

    private static Task WriteSubscriptionAsync(HttpContext context, string token, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct) =>
        FederationReplicaDelivery.WriteSubscriptionAsync(context, token, store, protection,
            state.Current with { Domains = [] }, time, ct);

    private static Task WriteOneConfigAsync(HttpContext context, string token, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct) =>
        WriteConfigAsync(context, token, null, store, protection, state, time, ct);

    private static Task WriteMemberConfigAsync(HttpContext context, string token, long memberId, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct) =>
        WriteConfigAsync(context, token, memberId, store, protection, state, time, ct);

    private static Task WriteConfigAsync(HttpContext context, string token, long? memberId, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct)
    {
        var settings = state.Current;
        return FederationReplicaDelivery.WriteConfigAsync(context, token, memberId, store, protection,
            settings with { Domains = [], IsEnabled = true }, time, ct, settings.IsEnabled ? null : "configs");
    }
}
