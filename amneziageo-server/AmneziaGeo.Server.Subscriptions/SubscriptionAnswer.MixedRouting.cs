using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Panel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Subscriptions;

public static partial class SubscriptionAnswer
{
    public const string MixedRoutingVersion = "v1";
    private const string RoutingQuery = "?format=mixed&routing=" + MixedRoutingVersion;

    private sealed record RoutedMixedFeed(
        int Format,
        IReadOnlyList<ConfigItem> Items,
        MixedFileReference RoutingCatalog);

    private sealed record MixedFileReference(string Revision, string Url);

    private sealed record MixedPresetBinding(string[] Ids, bool Only);

    private sealed record MixedRoutePayload(string[] Addresses, string[] Dns, bool FakeDns, string[] Pools);

    private sealed record MixedRouteReference(
        string State,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Source = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Revision = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MixedRoutePayload? Data = null);

    public static bool WantsMixedRouting(HttpRequest request) =>
        request.IsHttps && request.Query["format"] == MixedFormat && request.Query["routing"] == MixedRoutingVersion;

    public static bool AsksMixedPart(HttpRequest request) =>
        request.Query["format"] == MixedFormat
        && (request.Query.ContainsKey("part") || request.Query.ContainsKey("revision"));

    public static (string? Body, int Status) RenderMixedRouting(
        SubscriptionSet? set,
        string path,
        string? member = null)
    {
        if (set?.Routing is not { } routing || set.Xray is { Available: false })
        {
            return RenderSet(set, MixedFormat, path, member);
        }

        var items = ConfigItems.Of(set, path);
        if (items.Count == 0 || member is not null && !items.Any(item => item.Id == member))
        {
            return (null, StatusCodes.Status404NotFound);
        }

        var members = items.Select(item => item.Id);
        var snapshot = routing.For(members);
        if (snapshot is null)
        {
            return RenderSet(set, MixedFormat, path, member);
        }

        var profiles = snapshot.Profiles.ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        var routed = items.Select(item => profiles.TryGetValue(item.Id, out var profile)
            ? RoutedItem(item, profile, set)
            : item).ToArray();
        var body = CatalogBody(snapshot);
        var revision = ConfigRevision(body);
        var url = path + RoutingQuery + "&part=catalog&revision=" + revision;
        var catalog = new MixedFileReference(revision, url);
        var manifest = new RoutedMixedFeed(1, routed, catalog);
        return (JsonSerializer.Serialize(manifest, Web), StatusCodes.Status200OK);
    }

    private static ConfigItem RoutedItem(
        ConfigItem item,
        MixedProfileData profile,
        SubscriptionSet set)
    {
        var download = item.Url.Split('?')[0] + RoutingQuery;
        var link = DetachedAwg(set, item, profile);
        var revision = link is null ? item.Revision : ConfigRevision(link);
        var routes = new MixedRouteReference("removed");
        if (profile.Routes is { } network)
        {
            var data = Payload(network);
            var body = JsonSerializer.Serialize(data, Web);
            var stamp = ConfigRevision(body);
            var url = download + "&part=routes&revision=" + stamp;
            var source = network.OnDemand ? "subscription" : "inline";
            var inline = network.OnDemand ? null : data;
            routes = new MixedRouteReference("ready", source, stamp, url, inline);
        }

        var binding = new MixedPresetBinding(profile.Presets, profile.PresetsOnly);
        var routeNode = JsonSerializer.SerializeToElement(routes, Web);
        var presetNode = JsonSerializer.SerializeToElement(binding, Web);
        return item with { Url = download, Revision = revision, Routes = routeNode, Presets = presetNode };
    }

    private static string CatalogBody(MixedRoutingSnapshot snapshot)
    {
        var sources = snapshot.Sources ?? EmptySources;
        var body = new { snapshot.Presets, Sources = sources };
        return JsonSerializer.Serialize(body, Web);
    }

    private static readonly JsonElement EmptySources = JsonSerializer.SerializeToElement(new { items = Array.Empty<object>() });

    private static string? DetachedAwg(SubscriptionSet set, ConfigItem item, MixedProfileData? profile)
    {
        if (profile?.Routes is null || item.Protocol != "awg" || set.Awg is not { } awg)
        {
            return null;
        }

        var sheet = awg.Sheets.First(config => ConfigItems.Id(config.MemberId) == item.Id);
        return ClientLink.WithoutNetwork(sheet.Link);
    }

    private static async Task ReadMixedResourceAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        string id,
        string? member)
    {
        var request = context.Request;
        if (!WantsMixedRouting(request) || !Named(context, settings.Domains)
            || !(HttpMethods.IsHead(request.Method) || HttpMethods.IsGet(request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var scope = scopes.CreateScope();
        var source = scope.ServiceProvider.GetService<ISubscriptionSetSource>();
        var host = request.Host.Host;
        var query = MixedQuery(context, host, secure: true);
        var set = source is null ? null : await source.ReadSetAsync(id, host, query, context.RequestAborted)
            .ConfigureAwait(false);
        context.Response.Headers.Vary = DeviceVary + ", " + ClientSettingsSnapshot.Header;
        await WriteMixedResourceAsync(context, set, member).ConfigureAwait(false);
    }

    public static Task WriteMixedResourceAsync(
        HttpContext context,
        SubscriptionSet? set,
        string? member)
    {
        var request = context.Request;
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        if (!WantsMixedRouting(request) || set is null
            || !(HttpMethods.IsHead(request.Method) || HttpMethods.IsGet(request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        if (set.Xray is { Available: false })
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.CompletedTask;
        }

        var path = request.Path.ToUriComponent();
        var items = ConfigItems.Of(set, path);
        var members = items.Select(item => item.Id);
        var snapshot = set.Routing?.For(members);
        var item = items.FirstOrDefault(item => item.Id == member);
        var profile = snapshot?.Profiles.FirstOrDefault(profile => profile.Id == member);
        if (!AsksMixedPart(request) && item is not null)
        {
            var link = ConfigBody(set, item, profile);
            return WriteConfigLinkAsync(context, link, includeRevision: true);
        }

        var part = request.Query["part"].ToString();
        var body = part switch
        {
            "catalog" when member is null && snapshot is not null => CatalogBody(snapshot),
            "routes" when item is not null && profile?.Routes is { } network => RouteBody(network),
            _ => null
        };
        if (body is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        var revision = ConfigRevision(body);
        if (request.Query["revision"] != revision)
        {
            context.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
            return Task.CompletedTask;
        }

        return WriteConfigBodyAsync(context, body, includeRevision: true, "application/json; charset=utf-8");
    }

    private static string RouteBody(MixedRouteData routes)
    {
        var data = Payload(routes);
        return JsonSerializer.Serialize(data, Web);
    }

    private static MixedRoutePayload Payload(MixedRouteData routes) =>
        new(routes.Addresses, routes.Dns, routes.FakeDns, routes.Pools);

    private static string ConfigBody(SubscriptionSet set, ConfigItem item, MixedProfileData? profile)
    {
        if (item.Protocol == "awg")
        {
            return DetachedAwg(set, item, profile)
                ?? set.Awg!.Sheets.First(config => ConfigItems.Id(config.MemberId) == item.Id).Link;
        }

        var member = set.Xray!.Members.First(member => member.MemberId == item.Id);
        return member.Body();
    }
}
