using System.Buffers.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal static class FederationReplicaDelivery
{
    internal static async Task WriteSubscriptionAsync(
        HttpContext context, string token, FederationStore store, FederationReplicaProtection protection,
        SubscriptionSettings settings, TimeProvider time, CancellationToken ct)
    {
        var document = await ReadAsync(context, token, store, protection, settings, time, "subscriptions", ct).ConfigureAwait(false);
        if (document is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await SubscriptionAnswer.WriteNativeFeedAsync(context, document.Body, settings with { Title = string.Empty })
            .ConfigureAwait(false);
    }

    internal static async Task WriteConfigAsync(
        HttpContext context, string token, long? memberId, FederationStore store, FederationReplicaProtection protection,
        SubscriptionSettings settings, TimeProvider time, CancellationToken ct, string? role = null)
    {
        var document = await ReadAsync(context, token, store, protection, settings, time, role, ct).ConfigureAwait(false);
        var links = document is null ? null : FederationReplicaFormat.Links(document.Body, document.MemberIds);
        var index = memberId is null && links?.Length == 1 ? 0
            : memberId is { } id && document?.MemberIds is { } ids ? Array.IndexOf(ids, id) : -1;
        if (links is null || index < 0)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await SubscriptionAnswer.WriteConfigLinkAsync(context, links[index], includeRevision: true).ConfigureAwait(false);
    }

    private static async Task<FederationReplicaDocument?> ReadAsync(
        HttpContext context, string token, FederationStore store, FederationReplicaProtection protection,
        SubscriptionSettings settings, TimeProvider time, string? role, CancellationToken ct)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        if (!HttpMethods.IsGet(context.Request.Method) || !context.Request.IsHttps || !settings.IsEnabled
            || !FederationProtocol.ValidToken(token)
            || (settings.Domains.Count > 0 && !settings.Domains.Contains(context.Request.Host.Host, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        var hash = RefreshTokenStore.Fingerprint(token);
        var cutoff = time.GetUtcNow() - FederationReplicaSync.CacheLifetime;
        var replica = await store.FindReplicaAsync(hash, cutoff, ct, role).ConfigureAwait(false);
        var encoded = Base64Url.EncodeToString(hash);
        if (replica is null || protection.Read(encoded, replica.Body) is not { } body)
        {
            return null;
        }

        if (!replica.Extended)
        {
            return replica.Role == "subscriptions" ? new FederationReplicaDocument(encoded, body) : null;
        }

        try
        {
            var document = JsonSerializer.Deserialize<FederationReplicaDocument>(body, FederationProtocol.Json);
            return document is not null && document.Extended && document.TokenHash == encoded && document.DeliveryRole == replica.Role
                ? document : null;
        }
        catch (JsonException ex)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(FederationReplicaDelivery).FullName!)
                .LogWarning(ex, "Invalid stored federation replica");
            return null;
        }
    }
}
