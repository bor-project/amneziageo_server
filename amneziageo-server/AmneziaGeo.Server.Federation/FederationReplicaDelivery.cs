using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record FederationPublicAnswer(
    string View, string Role, FederationPublicProfile[] Profiles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FederationPublicXrayProfile[]? Xray = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Order = null);

internal static class FederationReplicaDelivery
{
    internal static void MapXrayFeeds(
        IEndpointRouteBuilder routes, Func<HttpContext, SubscriptionSettings> subscriptions, bool configs)
    {
        FederationXrayHelloSources.Map(routes, subscriptions, configs);
        var group = routes.MapGroup("/api/federation");
        var methods = new[] { HttpMethods.Get, HttpMethods.Head };
        group.MapMethods("/subscriptions/{token}/{memberId:long}", methods, (HttpContext http, string token, long memberId,
            FederationStore store, FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
        {
            var settings = subscriptions(http);
            return WriteConfigAsync(http, token, memberId, store, protection, settings, time, ct, "subscriptions");
        });
        group.MapMethods("/subscriptions/{token}/xray-{memberId:guid}", [HttpMethods.Get, HttpMethods.Head], (HttpContext http, string token, Guid memberId,
            FederationStore store, FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
        {
            var settings = subscriptions(http);
            return WriteXrayConfigAsync(http, token, memberId, store, protection, settings, time, "subscriptions", ct);
        });
        group.MapGet("/public/subscriptions/{token}/xray-{memberId:guid}", (HttpContext http, string token, Guid memberId,
            FederationStore store, FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
        {
            var settings = subscriptions(http);
            return WritePublicAsync(http, token, store, protection, settings, time, "subscriptions", ct, xrayId: memberId);
        });

        if (configs)
        {
            group.MapMethods("/xray/configs/{token}", [HttpMethods.Get, HttpMethods.Head], (HttpContext http, string token,
                FederationStore store, FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
            {
                var settings = subscriptions(http) with { IsEnabled = true, Domains = [] };
                return WriteXrayConfigAsync(http, token, null, store, protection, settings, time, "amnezia", ct);
            });
        }
    }

    internal static async Task WriteSubscriptionAsync(
        HttpContext context, string token, FederationStore store, FederationReplicaProtection protection,
        SubscriptionSettings settings, TimeProvider time, CancellationToken ct)
    {
        var head = HttpMethods.IsHead(context.Request.Method);
        var document = await ReadAsync(context, token, store, protection, settings, time, "subscriptions", ct, watch: head)
            .ConfigureAwait(false);
        var format = context.Request.Query["format"].ToString();
        var now = time.GetUtcNow();
        if (SubscriptionAnswer.AsksMixedPart(context.Request))
        {
            await WriteResourceAsync(context, document, null, now).ConfigureAwait(false);
            return;
        }

        var path = context.Request.PathBase.Add(context.Request.Path).ToUriComponent();
        var routing = SubscriptionAnswer.WantsMixedRouting(context.Request);
        var result = Render(document, format, path, now, routing);
        if (result.Body is not { } body)
        {
            context.Response.StatusCode = result.Status;
            return;
        }

        var delivery = settings with { Title = string.Empty };
        if (SubscriptionAnswer.IsSetFormat(format))
        {
            await SubscriptionAnswer.WriteSetBodyAsync(context, body, delivery, format).ConfigureAwait(false);
            return;
        }

        await SubscriptionAnswer.WriteNativeFeedAsync(context, body, delivery).ConfigureAwait(false);
    }

    internal static async Task WatchSubscriptionAsync(
        HttpContext context,
        string token,
        IServiceScopeFactory scopes,
        LinkedProfileChanges changes,
        Func<SubscriptionSettings> current)
    {
        var requested = context.Request.Query["format"].ToString();
        if (SubscriptionAnswer.AsksMixedPart(context.Request)
            || SubscriptionAnswer.IsSetFormat(requested)
                && (requested != "mixed" || context.Request.Headers.IfNoneMatch.Count == 0))
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<FederationStore>();
            var protection = services.GetRequiredService<FederationReplicaProtection>();
            var time = services.GetRequiredService<TimeProvider>();
            var settings = current();
            await WriteSubscriptionAsync(context, token, store, protection, settings, time, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        await changes.Subscriptions.WatchAsync(context, ReadRevisionAsync).ConfigureAwait(false);

        async Task<string?> ReadRevisionAsync(CancellationToken ct)
        {
            using var scope = scopes.CreateScope();
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<FederationStore>();
            var protection = services.GetRequiredService<FederationReplicaProtection>();
            var time = services.GetRequiredService<TimeProvider>();
            var settings = current();
            var document = await ReadAsync(context, token, store, protection, settings, time, "subscriptions", ct, watch: true)
                .ConfigureAwait(false);
            var active = current();
            if (document is null || !active.IsEnabled
                || !active.Domains.SequenceEqual(settings.Domains, StringComparer.OrdinalIgnoreCase))
            {
                return null;
            }

            var format = context.Request.Query["format"].ToString();
            var path = context.Request.PathBase.Add(context.Request.Path).ToUriComponent();
            var now = time.GetUtcNow();
            var routing = SubscriptionAnswer.WantsMixedRouting(context.Request);
            var result = Render(document, format, path, now, routing);
            return result.Body is null ? null : SubscriptionAnswer.Revision(result.Body);
        }
    }

    internal static async Task WriteConfigAsync(
        HttpContext context, string token, long? memberId, FederationStore store, FederationReplicaProtection protection,
        SubscriptionSettings settings, TimeProvider time, CancellationToken ct, string? role = null)
    {
        var routing = SubscriptionAnswer.WantsMixedRouting(context.Request) || SubscriptionAnswer.AsksMixedPart(context.Request);
        var head = routing && HttpMethods.IsHead(context.Request.Method);
        var document = await ReadAsync(context, token, store, protection, settings, time, role, ct, watch: head).ConfigureAwait(false);
        if (routing)
        {
            if (role != "subscriptions" || memberId is not { } member)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var idText = ConfigItems.Id(member);
            var now = time.GetUtcNow();
            await WriteResourceAsync(context, document, idText, now).ConfigureAwait(false);
            return;
        }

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

    internal static async Task WritePublicAsync(
        HttpContext context,
        string token,
        FederationStore store,
        FederationReplicaProtection protection,
        SubscriptionSettings settings,
        TimeProvider time,
        string role,
        CancellationToken ct,
        long? memberId = null,
        Guid? xrayId = null)
    {
        var document = await ReadAsync(context, token, store, protection, settings, time, role, ct, publicOnly: true)
            .ConfigureAwait(false);
        if (SubscriptionAnswer.WantsMixedRouting(context.Request) || SubscriptionAnswer.AsksMixedPart(context.Request)
            || document is not { IsPublic: true } || (document.IsXrayFormat
            ? !FederationXrayReplica.Valid(document) : !FederationReplicaSync.ValidPublicDocument(document)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var profiles = xrayId is null ? document.PublicProfiles ?? [] : [];
        if (memberId is { } id)
        {
            var profile = profiles.SingleOrDefault(item => item.MemberId == id);
            if (profile is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            profiles = [profile];
        }

        var now = time.GetUtcNow();
        var xray = memberId is null ? document.PublicXray?.Where(item => item.Active(now)
            && (xrayId is null || item.Id == xrayId)).ToArray() : null;
        if (profiles.Length == 0 && xray is not { Length: > 0 })
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var order = default(string[]);
        if (document.Order is { } original && memberId is null && xrayId is null)
        {
            var awgIds = profiles.Select(item => ConfigItems.Id(item.MemberId));
            var xrayIds = (xray ?? []).Select(item => "xray-" + item.Id.ToString("D"));
            var ids = awgIds.Concat(xrayIds).ToHashSet(StringComparer.Ordinal);
            order = [.. original.Where(ids.Contains)];
        }

        var views = profiles.Select(item => item with { Proof = null }).ToArray();
        var answer = new FederationPublicAnswer("public", role, views, xray is { Length: > 0 } ? xray : null, order);
        var json = JsonSerializer.Serialize(answer, FederationProtocol.Json);
        context.Response.Headers.ETag = "\"" + SubscriptionAnswer.Revision(json) + "\"";
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(json, ct).ConfigureAwait(false);
    }

    internal static async Task WriteXrayConfigAsync(
        HttpContext context,
        string token,
        Guid? memberId,
        FederationStore store,
        FederationReplicaProtection protection,
        SubscriptionSettings settings,
        TimeProvider time,
        string role,
        CancellationToken ct)
    {
        var head = HttpMethods.IsHead(context.Request.Method);
        var document = await ReadAsync(context, token, store, protection, settings, time, role, ct, watch: head).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (SubscriptionAnswer.WantsMixedRouting(context.Request) || SubscriptionAnswer.AsksMixedPart(context.Request))
        {
            if (role != "subscriptions" || memberId is not { } member)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var idText = $"xray-{member:D}";
            await WriteResourceAsync(context, document, idText, now).ConfigureAwait(false);
            return;
        }

        var eligible = document?.Xray?.Where(profile => profile.Active(now) && (memberId is null || profile.Id == memberId))
            .ToArray();
        if (eligible is not [var profile])
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await SubscriptionAnswer.WriteXrayMemberAsync(context, profile.Links).ConfigureAwait(false);
    }

    private static Task WriteResourceAsync(
        HttpContext context,
        FederationReplicaDocument? document,
        string? member,
        DateTimeOffset now)
    {
        var set = document is { IsPublic: false, Role: null } ? FederationXrayReplica.Set(document, now) : null;
        return SubscriptionAnswer.WriteMixedResourceAsync(context, set, member);
    }

    private static (string? Body, int Status) Render(
        FederationReplicaDocument? document,
        string format,
        string path,
        DateTimeOffset now,
        bool routing)
    {
        if (document is null)
        {
            return (null, StatusCodes.Status404NotFound);
        }

        if (!SubscriptionAnswer.IsSetFormat(format))
        {
            return (document.Body, document.Body is null ? StatusCodes.Status404NotFound : StatusCodes.Status200OK);
        }

        var set = FederationXrayReplica.Set(document, now);
        return routing ? SubscriptionAnswer.RenderMixedRouting(set, path) : SubscriptionAnswer.RenderSet(set, format, path);
    }

    private static async Task<FederationReplicaDocument?> ReadAsync(
        HttpContext context,
        string token,
        FederationStore store,
        FederationReplicaProtection protection,
        SubscriptionSettings settings,
        TimeProvider time,
        string? role,
        CancellationToken ct,
        bool publicOnly = false,
        bool watch = false)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        var method = watch ? HttpMethods.IsHead(context.Request.Method) : HttpMethods.IsGet(context.Request.Method);
        if (!method || !context.Request.IsHttps || !settings.IsEnabled
            || !FederationProtocol.ValidToken(token)
            || (settings.Domains.Count > 0 && !settings.Domains.Contains(context.Request.Host.Host, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        var hash = RefreshTokenStore.Fingerprint(token);
        var now = time.GetUtcNow();
        var cutoff = now - FederationReplicaSync.CacheLifetime;
        var replica = await store.FindReplicaAsync(hash, cutoff, ct, role, publicOnly).ConfigureAwait(false);
        if (replica is null || replica.PublicOnly != publicOnly
            || !await context.RequestServices.GetRequiredService<IFederationAvailability>()
                .HasAsync(replica.Role, ct).ConfigureAwait(false))
        {
            return null;
        }

        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(FederationReplicaDelivery).FullName!);
        var deliveredAt = time.GetUtcNow();
        return ReadCached(replica, protection, logger, deliveredAt);
    }

    internal static FederationReplicaDocument? ReadCached(
        FederationReplica replica,
        FederationReplicaProtection protection,
        ILogger logger,
        DateTimeOffset now)
    {
        var encoded = Base64Url.EncodeToString(replica.TokenHash);
        if (protection.Read(encoded, replica.Body) is not { } body)
        {
            return null;
        }

        if (!replica.Extended)
        {
            return !replica.PublicOnly && replica.Role == "subscriptions" && FederationReplicaFormat.ValidBody(body) ? new FederationReplicaDocument(encoded, body) : null;
        }

        try
        {
            var document = JsonSerializer.Deserialize<FederationReplicaDocument>(body, FederationProtocol.Json);
            return document is not null && document.Extended && document.TokenHash == encoded
                && document.DeliveryRole == replica.Role && document.IsPublic == replica.PublicOnly
                && (document.ExpiresAt is null || document.ExpiresAt > now)
                && (!document.IsXrayFormat || FederationXrayReplica.Valid(document)) ? document : null;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Invalid stored federation replica");
            return null;
        }
    }
}
