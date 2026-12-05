using System.Buffers.Text;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal static class FederationReplicaFeedEndpoints
{
    internal static IEndpointRouteBuilder MapFederationReplicaFeeds(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/federation");
        group.MapGet("/subscriptions/{token}", WriteSubscriptionAsync);
        group.MapGet("/configs/{token}", WriteConfigAsync);

        return routes;
    }

    private static async Task WriteSubscriptionAsync(HttpContext context, string token, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct)
    {
        var body = await ReadAsync(context, token, store, protection, state, time, ct).ConfigureAwait(false);
        if (body is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await SubscriptionAnswer.WriteNativeFeedAsync(context, body, state.Current with { Title = string.Empty })
            .ConfigureAwait(false);
    }

    private static async Task WriteConfigAsync(HttpContext context, string token, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct)
    {
        var body = await ReadAsync(context, token, store, protection, state, time, ct).ConfigureAwait(false);
        if (body is null || FederationReplicaFeeds.Link(body) is not { } link)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await SubscriptionAnswer.WriteConfigLinkAsync(context, link, includeRevision: true).ConfigureAwait(false);
    }

    private static async Task<string?> ReadAsync(HttpContext context, string token, FederationStore store,
        FederationReplicaProtection protection, SubscriptionState state, TimeProvider time, CancellationToken ct)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        if (!HttpMethods.IsGet(context.Request.Method) || !context.Request.IsHttps
            || !state.Current.IsEnabled || !FederationProtocol.ValidToken(token))
        {
            return null;
        }

        var hash = RefreshTokenStore.Fingerprint(token);
        var cutoff = time.GetUtcNow() - FederationReplicaSync.CacheLifetime;
        var replica = await store.FindReplicaAsync(hash, cutoff, ct).ConfigureAwait(false);
        return replica is null ? null : protection.Read(Base64Url.EncodeToString(hash), replica.Body);
    }
}
