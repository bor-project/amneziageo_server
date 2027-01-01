using AmneziaGeo.Server.Core.Panel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Subscriptions;

public static partial class SubscriptionAnswer
{
    private static async Task WriteHappAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        string id)
    {
        if (!HappRequest(context, settings))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var scope = scopes.CreateScope();
        var provider = scope.ServiceProvider;
        var source = provider.GetService<ISubscriptionSetSource>();
        var report = provider.GetService<IHappRoutingSource>();
        var origin = HappOrigin(context.Request);
        var host = origin.IdnHost;
        var download = DownloadQuery(context, null);
        var query = download with
        {
            AmneziaGeo = false,
            DeviceDownload = HttpMethods.IsGet(context.Request.Method),
            DevicePreview = HttpMethods.IsHead(context.Request.Method),
            IncludeRouting = true,
            IncludeRestrictedRouting = true,
        };
        var ct = context.RequestAborted;
        var set = source is null ? null : await source.ReadSetAsync(id, host, query, ct).ConfigureAwait(false);
        if (set?.Xray is not { Available: true, Members.Count: > 0 } xray)
        {
            context.Response.StatusCode = set?.Xray?.Available == false
                ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound;
            return;
        }

        var members = SubscriptionSet.Ordered(xray.Members, set.Order, item => item.MemberId);
        var ids = members.Select(item => item.MemberId).ToArray();
        var key = "ordinary/" + id;
        var routing = report is null ? null : await report.ReadAsync(set.Routing, ids, key, origin, ct).ConfigureAwait(false);
        var links = members.SelectMany(item => item.Links);
        await WriteHappBodyAsync(context, settings, links, routing).ConfigureAwait(false);
    }

    private static async Task WritePersonalHappAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        Guid subscription)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers["Referrer-Policy"] = "no-referrer";
        if (!HappRequest(context, settings) || Single(request.Query["access"]) is not { } ticket)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var scope = scopes.CreateAsyncScope();
        await using var release = scope.ConfigureAwait(false);
        var source = scope.ServiceProvider.GetService<IPersonalHappSource>();
        var origin = HappOrigin(request);
        var hardware = NormalizeDevice(Single(request.Headers[DeviceHeader]));
        var activate = HttpMethods.IsGet(request.Method);
        var input = new PersonalHappRequest(subscription, ticket, origin, hardware, activate);
        if (source is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var result = await source.ReadAsync(input, settings, context.RequestAborted).ConfigureAwait(false);
        if (result.Error == "device-id-required")
        {
            headers["x-hwid-not-supported"] = "true";
        }
        else if (result.Error == "device-mismatch")
        {
            headers["x-hwid-limit-reached"] = "true";
        }

        context.Response.StatusCode = result.Status;
        if (result.Links is { Count: > 0 } links)
        {
            var view = settings with { Title = result.Title ?? settings.Title };
            await WriteHappBodyAsync(context, view, links, result.Routing).ConfigureAwait(false);
        }
    }

    private static bool HappRequest(HttpContext context, SubscriptionSettings settings) =>
        context.Request.IsHttps && Named(context, settings.Domains)
        && (HttpMethods.IsHead(context.Request.Method) || HttpMethods.IsGet(context.Request.Method))
        && (context.Request.Query["routing"].Count == 0
            || Single(context.Request.Query["routing"]) is "add" or "onadd");

    private static Uri HappOrigin(HttpRequest request) =>
        new("https://" + request.Host.ToUriComponent());

    private static Task WriteHappBodyAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IEnumerable<string> links,
        HappRouting? routing)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.Vary = DeviceVary;
        var json = request.Query["format"] == HappExport.JsonFormat;
        var activate = request.Query["routing"] == "onadd";
        var feed = HappExport.Render(links, routing, json, activate);
        if (feed is null)
        {
            if (routing is not null)
            {
                var reasons = routing.Warnings.ToHashSet(StringComparer.Ordinal);
                if (routing.Required)
                {
                    reasons.Add("mandatory-presets");
                }

                var ordered = reasons.Order(StringComparer.Ordinal);
                headers["X-AmneziaGeo-Happ-Warnings"] = string.Join(',', ordered);
            }

            context.Response.StatusCode = StatusCodes.Status406NotAcceptable;
            return Task.CompletedTask;
        }

        if (feed.RoutingHeader is { } header)
        {
            headers["Routing"] = header;
        }
        if (feed.Warnings.Length > 0)
        {
            headers["X-AmneziaGeo-Happ-Warnings"] = string.Join(',', feed.Warnings);
        }

        var representation = feed.Body + "\n" + feed.RoutingHeader;
        var revision = Revision(representation);
        if (Matches(request, revision))
        {
            WriteRevision(context, revision);
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }

        var content = json ? "application/json; charset=utf-8" : "text/plain; charset=utf-8";
        return WriteFeedAsync(context, feed.Body, settings, null, content, revision);
    }
}
