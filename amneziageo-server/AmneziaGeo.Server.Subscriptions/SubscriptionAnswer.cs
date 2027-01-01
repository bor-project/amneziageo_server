using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace AmneziaGeo.Server.Subscriptions;

/// <summary>
/// The configuration a device asks to hold.
/// </summary>
public sealed record HoldRequest(string? Key);

/// <summary>
/// Until when a device holds a configuration, in unix seconds.
/// </summary>
public sealed record HoldBody(long Until);

/// <summary>
/// Why a device is not let in and since when another one holds the configuration, in unix seconds.
/// </summary>
public sealed record BusyBody(string Error, string Message, long Since);

/// <summary>
/// Answers the clients that read a subscription and names where they read it.
/// </summary>
public static partial class SubscriptionAnswer
{
    /// <summary>
    /// The header a device names itself in.
    /// </summary>
    public const string DeviceHeader = "X-Hwid";

    /// <summary>
    /// The header that marks the answer of an AmneziaGeo panel with the format of the answer.
    /// </summary>
    public const string MarkHeader = "X-AmneziaGeo-Subscription";

    private const string MarkFormat = "1";

    private const string HoldTail = "/hold";
    private const string XrayFormat = "xray";
    private const string XrayPlainFormat = "xray-plain";
    private const string JsonFormat = "xray-json";
    private const string MihomoFormat = "mihomo";
    private const string ClashFormat = "clash";
    private const string MixedFormat = "mixed";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const int MaxDevice = 128;
    private const string DeviceVary = "Accept, " + DeviceHeader + ", X-AmneziaGeo-Client";

    private const int PlainPort = 80;

    private const int SecurePort = 443;

    private const int RevisionLength = 32;

    /// <summary>
    /// Returns the subscription a path asks for, null for a path outside the subscriptions.
    /// </summary>
    public static string? Asked(PathString path, SubscriptionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var text = path.Value ?? string.Empty;
        var prefix = settings.Prefix;
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var id = text[prefix.Length..];

        return ClientRules.IsSubscription(id) ? id : null;
    }

    /// <summary>
    /// Returns the configuration a path asks for, the subscription it belongs to and the identifier of the
    /// configuration, null for a path that names no configuration.
    /// </summary>
    public static (string Subscription, string Config)? AskedConfig(PathString path, SubscriptionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var text = path.Value ?? string.Empty;
        var prefix = settings.Prefix;
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var parts = text[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return parts.Length == 2
            && ClientRules.IsSubscription(parts[0])
            && (long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var config) && config > 0
                || XraySubscriptionMember.IsId(parts[1]))
                ? (parts[0], parts[1])
                : null;
    }

    /// <summary>
    /// Returns the subscription a hold is asked of, null for a path that is not one.
    /// </summary>
    public static string? AskedHold(PathString path, SubscriptionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var text = path.Value ?? string.Empty;

        return text.EndsWith(HoldTail, StringComparison.Ordinal)
            ? Asked(new PathString(text[..^HoldTail.Length]), settings)
            : null;
    }

    /// <summary>
    /// Writes the subscription or the hold a request asks for, 404 when no client carries it.
    /// </summary>
    public static async Task WriteAsync(HttpContext context, SubscriptionSettings settings, IServiceScopeFactory scopes)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(scopes);

        if (!settings.IsEnabled)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (GeoPath(context.Request.Path, settings) is { } geo)
        {
            await WriteGeoAsync(context, settings, scopes, geo).ConfigureAwait(false);
            return;
        }

        if (PersonalPath(context.Request.Path, settings) is { } personal)
        {
            var purpose = context.Request.Query["format"].ToString();
            if (HappExport.Recognizes(purpose))
            {
                if (personal.Download is null && !personal.Applied && !personal.Usage)
                {
                    await WritePersonalHappAsync(context, settings, scopes, personal.Subscription).ConfigureAwait(false);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                }

                return;
            }

            await WritePersonalAsync(context, settings, scopes, personal).ConfigureAwait(false);
            return;
        }

        if (AskedHold(context.Request.Path, settings) is { } holding)
        {
            await HoldAsync(context, settings, scopes, holding).ConfigureAwait(false);

            return;
        }

        if (AskedConfig(context.Request.Path, settings) is { } one)
        {
            if (context.Request.Query["format"] == MixedFormat
                && (WantsMixedRouting(context.Request) || AsksMixedPart(context.Request)))
            {
                await ReadMixedResourceAsync(context, settings, scopes, one.Subscription, one.Config).ConfigureAwait(false);
                return;
            }

            if (XraySubscriptionMember.IsId(one.Config))
            {
                await WriteXrayConfigAsync(context, settings, scopes, one.Subscription, one.Config).ConfigureAwait(false);
            }
            else
            {
                var mixed = context.Request.Query["format"] == MixedFormat;
                await WriteConfigAsync(context, settings, scopes, one.Subscription, one.Config, includeRevision: mixed)
                    .ConfigureAwait(false);
            }

            return;
        }

        var id = Asked(context.Request.Path, settings);
        if (id is not null && context.Request.Query["format"] == MixedFormat && AsksMixedPart(context.Request))
        {
            await ReadMixedResourceAsync(context, settings, scopes, id, null).ConfigureAwait(false);
            return;
        }
        var format = context.Request.Query["format"].ToString();
        if (id is not null && HappExport.Recognizes(format))
        {
            await WriteHappAsync(context, settings, scopes, id).ConfigureAwait(false);
            return;
        }
        if (UsesPanelFormat(context, settings))
        {
            await WriteSetAsync(context, id, settings, scopes).ConfigureAwait(false);
            return;
        }

        if (id is not null && settings.IsEnabled && HttpMethods.IsHead(context.Request.Method) && Named(context, settings.Domains))
        {
            await WatchAsync(context, id, settings, scopes).ConfigureAwait(false);
            return;
        }

        if (id is null || !HttpMethods.IsGet(context.Request.Method) || !Named(context, settings.Domains))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        using var scope = scopes.CreateScope();
        var feed = await scope.ServiceProvider.GetRequiredService<ISubscriptionSource>()
            .ReadAsync(id, context.Request.Host.Host, context.RequestAborted)
            .ConfigureAwait(false);
        if (feed is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        var page = WantsPage(context.Request.Headers.Accept)
            ? scope.ServiceProvider.GetService<SubscriptionPage>()?.Text(View(feed, settings, id, context.Request.Host.Host)) ?? string.Empty
            : string.Empty;
        if (page.Length > 0)
        {
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.Vary = "Accept";
            headers.ContentSecurityPolicy = SubscriptionPage.Policy;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(page, context.RequestAborted).ConfigureAwait(false);

            return;
        }

        await WriteNativeFeedAsync(context, feed.Body, settings, feed.Usage).ConfigureAwait(false);
    }

    /// <summary>
    /// Recognizes subscription resources served by the panel.
    /// </summary>
    public static bool UsesPanelFormat(HttpContext context, SubscriptionSettings settings)
    {
        var format = context.Request.Query["format"].ToString();
        return IsSetFormat(format)
            || AskedConfig(context.Request.Path, settings) is { } item && XraySubscriptionMember.IsId(item.Config);
    }

    public static bool IsSetFormat(string format) =>
        format is XrayFormat or XrayPlainFormat or MixedFormat || IsExport(format) || HappExport.Recognizes(format);

    private static bool IsExport(string format) => format is JsonFormat or MihomoFormat or ClashFormat;

    private static string ContentType(string format) => format switch
    {
        MixedFormat or JsonFormat => "application/json; charset=utf-8",
        MihomoFormat or ClashFormat => "application/yaml; charset=utf-8",
        _ => "text/plain; charset=utf-8"
    };

    private static async Task WriteSetAsync(
        HttpContext context,
        string? id,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes)
    {
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.Vary = DeviceVary;
        if (id is null || !Named(context, settings.Domains)
            || !(HttpMethods.IsHead(request.Method) || HttpMethods.IsGet(request.Method)))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var format = request.Query["format"].ToString();
        var host = request.Host.Host;
        var path = request.PathBase.Add(request.Path).ToUriComponent();
        var query = DownloadQuery(context, null);
        if (format == MixedFormat)
        {
            context.Response.Headers.Vary = DeviceVary + ", " + ClientSettingsSnapshot.Header;
            query = MixedQuery(context, host, request.IsHttps) with { Deny = query.Deny };
        }

        if (format == MixedFormat && HttpMethods.IsHead(request.Method) && request.Headers.IfNoneMatch.Count > 0)
        {
            var changes = FindChanges(scopes);
            if (changes is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await changes.WatchAsync(context, RevisionAsync).ConfigureAwait(false);
            return;
        }

        var view = await ReadSetAsync(scopes, format, id, host, path, query, context.RequestAborted).ConfigureAwait(false);
        if (view.Body is not { } body)
        {
            context.Response.StatusCode = view.Status;
            return;
        }

        await WriteSetBodyAsync(context, body, settings, format).ConfigureAwait(false);

        async Task<string?> RevisionAsync(CancellationToken ct)
        {
            var current = await ReadSetAsync(scopes, format, id, host, path, query, ct).ConfigureAwait(false);
            if (current.Body is null)
            {
                context.Response.StatusCode = current.Status;
            }

            return current.Body is { } value ? Revision(value) : null;
        }
    }

    private static async Task<(string? Body, int Status)> ReadSetAsync(
        IServiceScopeFactory scopes,
        string format,
        string id,
        string host,
        string path,
        XraySubscriptionQuery query,
        CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        if (format == MixedFormat)
        {
            var source = scope.ServiceProvider.GetService<ISubscriptionSetSource>();
            var feed = source is null ? null : await source.ReadSetAsync(id, host, query, ct).ConfigureAwait(false);
            return query.IncludeRouting ? RenderMixedRouting(feed, path) : RenderSet(feed, format, path);
        }

        var xray = scope.ServiceProvider.GetService<IXraySubscriptionSource>();
        var subscription = xray is null ? null : await xray.ReadXrayAsync(id, query, ct).ConfigureAwait(false);
        var set = new SubscriptionSet(null, subscription);
        return RenderSet(set, format, path);
    }

    private sealed record MixedFeed(int Format, IReadOnlyList<ConfigItem> Items);

    /// <summary>
    /// Builds the selected protocol view of a subscription.
    /// </summary>
    public static string? SetBody(SubscriptionSet set, string format, string path) => RenderSet(set, format, path).Body;

    public static string? MixedBody(
        SubscriptionSet? set,
        string path,
        string member) => RenderSet(set, MixedFormat, path, member).Body;

    public static (string? Body, int Status) RenderSet(SubscriptionSet? set, string format, string path) =>
        RenderSet(set, format, path, null);

    private static (string? Body, int Status) RenderSet(
        SubscriptionSet? set,
        string format,
        string path,
        string? member)
    {
        if (set is null)
        {
            return (null, StatusCodes.Status404NotFound);
        }
        if (set.Xray is { Available: false })
        {
            return (null, StatusCodes.Status503ServiceUnavailable);
        }
        if (format == MixedFormat)
        {
            var items = ConfigItems.Of(set, path);
            var manifest = new MixedFeed(1, items);
            return items.Count == 0 || member is not null && !items.Any(item => item.Id == member)
                ? (null, StatusCodes.Status404NotFound)
                : (JsonSerializer.Serialize(manifest, Web), StatusCodes.Status200OK);
        }

        if (!IsSetFormat(format) || set.Xray is not { Members.Count: > 0 } xray)
        {
            return (null, StatusCodes.Status404NotFound);
        }

        var members = SubscriptionSet.Ordered(xray.Members, set.Order, item => item.MemberId);
        if (members.Count == 0)
        {
            return (null, StatusCodes.Status404NotFound);
        }
        var links = members.SelectMany(member => member.Links).Distinct(StringComparer.Ordinal);
        var body = RenderLinks(links, format);
        return (body, body is null ? StatusCodes.Status406NotAcceptable : StatusCodes.Status200OK);
    }

    private static string? RenderLinks(IEnumerable<string> links, string format)
    {
        if (IsExport(format))
        {
            var target = format == ClashFormat ? MihomoFormat : format;
            return XrayProfileExport.Render(links, target);
        }
        var encoded = format == XrayFormat;
        return XraySubscriptionMember.Body(links, encoded);
    }

    /// <summary>
    /// Writes a subscription view with its revision.
    /// </summary>
    public static Task WriteSetBodyAsync(HttpContext context, string body, SubscriptionSettings settings, string format)
    {
        var revision = Revision(body);
        if (Matches(context.Request, revision))
        {
            WriteRevision(context, revision);
            context.Response.StatusCode = StatusCodes.Status304NotModified;
            return Task.CompletedTask;
        }

        var contentType = ContentType(format);
        return WriteFeedAsync(context, body, settings, null, contentType);
    }

    private static bool Matches(HttpRequest request, string revision)
    {
        var expected = new EntityTagHeaderValue("\"" + revision + "\"");
        var supplied = request.GetTypedHeaders().IfNoneMatch;
        return supplied.Any(tag => tag == EntityTagHeaderValue.Any || expected.Compare(tag, useStrongComparison: false));
    }

    private static async Task WatchAsync(
        HttpContext context,
        string id,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes)
    {
        var changes = FindChanges(scopes);
        if (changes is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await changes.WatchAsync(context, ReadAsync).ConfigureAwait(false);

        async Task<string?> ReadAsync(CancellationToken ct)
        {
            using var scope = scopes.CreateScope();
            var source = scope.ServiceProvider.GetRequiredService<ISubscriptionSource>();
            var host = context.Request.Host.Host;
            return await source.RevisionAsync(id, host, settings, ct).ConfigureAwait(false);
        }
    }

    private static SubscriptionChanges? FindChanges(IServiceScopeFactory scopes)
    {
        using var scope = scopes.CreateScope();
        return scope.ServiceProvider.GetService<SubscriptionChanges>();
    }

    internal static void WriteRevision(HttpContext context, string revision)
    {
        var headers = context.Response.Headers;
        headers.ETag = "\"" + revision + "\"";
        headers[MarkHeader] = MarkFormat;
        if (headers.Vary.Count == 0)
        {
            headers.Vary = "Accept";
        }
    }

    /// <summary>
    /// Writes a native subscription feed.
    /// </summary>
    public static Task WriteNativeFeedAsync(HttpContext context, string body, SubscriptionSettings settings, string? usage = null) =>
        WriteFeedAsync(context, body, settings, usage, "text/plain; charset=utf-8");

    private static Task WriteFeedAsync(
        HttpContext context,
        string body,
        SubscriptionSettings settings,
        string? usage,
        string contentType)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(settings);

        context.Response.Headers.CacheControl = "no-store";
        var revision = Revision(body);
        WriteRevision(context, revision);
        return WriteFeedContentAsync(context, body, settings, usage, contentType);
    }

    private static Task WriteFeedContentAsync(
        HttpContext context,
        string body,
        SubscriptionSettings settings,
        string? usage,
        string contentType)
    {
        var headers = context.Response.Headers;
        headers["Profile-Update-Interval"] = settings.UpdateHours.ToString(CultureInfo.InvariantCulture);
        if (usage is not null)
        {
            headers["Subscription-Userinfo"] = usage;
        }

        if (settings.Title.Length > 0)
        {
            headers["Profile-Title"] = ClientFeed.Title(settings.Title);
        }

        context.Response.ContentType = contentType;
        return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask
            : context.Response.WriteAsync(body, context.RequestAborted);
    }

    /// <summary>
    /// Serves a published configuration and its revision.
    /// </summary>
    public static Task WritePublishedConfigAsync(HttpContext context, SubscriptionSettings settings, IServiceScopeFactory scopes)
    {
        if (AskedConfig(context.Request.Path, settings) is not { } item)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return XraySubscriptionMember.IsId(item.Config)
            ? WriteXrayConfigAsync(context, settings, scopes, item.Subscription, item.Config)
            : WriteConfigAsync(context, settings, scopes, item.Subscription, item.Config, includeRevision: true);
    }

    public static XraySubscriptionQuery XrayQuery(
        HttpRequest request,
        string? memberId = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var values = request.Headers[DeviceHeader];
        var device = values.Count == 1 ? NormalizeDevice(values[0]) : null;
        return new XraySubscriptionQuery(device, memberId);
    }

    public static XraySubscriptionQuery MixedQuery(
        HttpContext context,
        string host,
        bool secure)
    {
        var metadata = context.Request.Headers["X-AmneziaGeo-Client"];
        var native = secure && metadata.Count == 1 && metadata[0] == "1";
        var include = secure && ClientSettingsSnapshot.Requested(context);
        var query = XrayQuery(context.Request);
        var routing = secure && WantsMixedRouting(context.Request);
        return query with { AmneziaGeo = native, Host = host, IncludeClientSettings = include, IncludeRouting = routing };
    }

    public static string? NormalizeDevice(string? value)
    {
        var device = value?.Trim();
        return device is { Length: > 0 and <= MaxDevice } && !device.Contains(',') && !device.Any(char.IsControl)
            ? device
            : null;
    }

    private static async Task WriteXrayConfigAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        string id,
        string config)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers.Vary = DeviceVary;
        var request = context.Request;
        if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) || !Named(context, settings.Domains))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var scope = scopes.CreateScope();
        var source = scope.ServiceProvider.GetService<IXraySubscriptionSource>();
        var query = DownloadQuery(context, config);
        var feed = source is null ? null : await source.ReadXrayAsync(id, query, context.RequestAborted).ConfigureAwait(false);
        var member = feed?.Members.FirstOrDefault(one => one.MemberId == config);
        if (feed?.Available != true || member is null)
        {
            context.Response.StatusCode = feed?.Available == false ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status404NotFound;
            return;
        }

        await WriteXrayMemberAsync(context, member.Links).ConfigureAwait(false);
    }

    private static XraySubscriptionQuery DownloadQuery(HttpContext context, string? config)
    {
        var request = context.Request;
        var query = XrayQuery(request, config);
        var metadata = request.Headers["X-AmneziaGeo-Client"];
        var amnezia = metadata.Count == 1 && metadata[0] == "1";
        var format = request.Query["format"].ToString();
        var allowDevice = !amnezia && format != MixedFormat && request.IsHttps
            && (IsSetFormat(format) || config is not null && format.Length == 0);
        return query with
        {
            AmneziaGeo = amnezia && request.IsHttps,
            DeviceDownload = allowDevice && HttpMethods.IsGet(request.Method),
            DevicePreview = allowDevice && HttpMethods.IsHead(request.Method),
            Host = request.Host.Host,
            Deny = Notify
        };

        void Notify(string error)
        {
            if (error == "device-id-required")
            {
                context.Response.Headers["x-hwid-not-supported"] = "true";
            }
            if (error == "device-mismatch")
            {
                context.Response.Headers["x-hwid-limit-reached"] = "true";
            }
        }
    }

    public static Task WriteXrayMemberAsync(HttpContext context, IReadOnlyList<string> links)
    {
        var format = context.Request.Query["format"].ToString();
        var body = RenderLinks(links, format);
        if (body is null)
        {
            context.Response.StatusCode = StatusCodes.Status406NotAcceptable;
            return Task.CompletedTask;
        }
        var contentType = IsExport(format) ? ContentType(format) : "text/plain; charset=utf-8";
        return WriteConfigBodyAsync(context, body, true, contentType);
    }

    private static async Task WriteConfigAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        string id,
        string config,
        bool includeRevision = false)
    {
        if (!HttpMethods.IsGet(context.Request.Method) || !Named(context, settings.Domains))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        using var scope = scopes.CreateScope();
        var feed = await scope.ServiceProvider.GetRequiredService<ISubscriptionSource>()
            .ReadAsync(id, context.Request.Host.Host, context.RequestAborted)
            .ConfigureAwait(false);
        var sheet = feed?.Sheets.FirstOrDefault(one => string.Equals(one.MemberId.ToString(CultureInfo.InvariantCulture), config, StringComparison.Ordinal));
        if (sheet is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        await WriteConfigLinkAsync(context, sheet.Link, includeRevision).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a published configuration link.
    /// </summary>
    public static Task WriteConfigLinkAsync(HttpContext context, string link, bool includeRevision) =>
        WriteConfigBodyAsync(context, link, includeRevision, "text/plain; charset=utf-8");

    private static Task WriteConfigBodyAsync(
        HttpContext context,
        string link,
        bool includeRevision,
        string contentType)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(link);

        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        if (headers.Vary.Count == 0)
        {
            headers.Vary = "Accept";
        }
        headers[MarkHeader] = MarkFormat;
        if (includeRevision)
        {
            var revision = ConfigRevision(link);
            headers.ETag = "\"" + revision + "\"";
            if (Matches(context.Request, revision))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return Task.CompletedTask;
            }
        }

        context.Response.ContentType = contentType;
        return HttpMethods.IsHead(context.Request.Method) ? Task.CompletedTask
            : context.Response.WriteAsync(link, context.RequestAborted);
    }

    /// <summary>
    /// Returns whether a request takes the page of the subscription: a browser names it among what it takes, an
    /// application does not.
    /// </summary>
    public static bool WantsPage(StringValues accept)
    {
        return MediaTypeHeaderValue.TryParseList(accept, out var kinds)
            && kinds.Any(kind => kind.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase) && kind.Quality is null or > 0);
    }

    /// <summary>
    /// Returns what the page of a subscription shows, titled by the host it is read at while the subscriptions carry
    /// no title.
    /// </summary>
    public static SubscriptionView View(ClientFeed feed, SubscriptionSettings settings, string id, string host)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(host);

        return new SubscriptionView(
            settings.Title.Length > 0 ? settings.Title : host,
            id,
            settings.UpdateHours,
            feed.Upload,
            feed.Download,
            feed.Total,
            feed.Sheets);
    }

    /// <summary>
    /// Returns the address a client of an endpoint reads its subscription at, empty when the subscriptions are off or
    /// the client carries none.
    /// </summary>
    public static string Address(
        SubscriptionSettings settings,
        PanelSettings panel,
        bool panelSecure,
        string host,
        ServerConfig endpoint,
        string id,
        CertificateSelection? selection = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(panel);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(id);

        if (!settings.IsEnabled || id.Length == 0)
        {
            return string.Empty;
        }

        if (!settings.Separate)
        {
            var named = Name(settings, panel, endpoint.Host.Length > 0 ? endpoint.Host : host);

            return "https://" + Bracketed(named) + Port(ConfigServices.Port(endpoint), SecurePort) + settings.Prefix + id;
        }

        var secure = panelSecure || (settings.Port != panel.Port && settings.Certificate.Length > 0)
            || selection?.Has(TlsTransport.Tcp, new IPEndPoint(IPAddress.Any, settings.Port)) == true;

        return (secure ? "https://" : "http://")
            + Bracketed(Name(settings, panel, host))
            + Port(settings.Port, secure ? SecurePort : PlainPort)
            + settings.Prefix
            + id;
    }

    /// <summary>
    /// Returns a subscription address for Xray clients.
    /// </summary>
    public static string XrayAddress(
        SubscriptionSettings settings,
        PanelSettings panel,
        bool panelSecure,
        string host,
        string id,
        CertificateSelection? selection = null,
        bool mixed = false)
    {
        if (!settings.IsEnabled || !ClientRules.IsSubscription(id))
        {
            return string.Empty;
        }

        var port = settings.Separate ? settings.Port : panel.Port;
        var point = new IPEndPoint(IPAddress.Any, port);
        var secure = panelSecure || (port != panel.Port && settings.Certificate.Length > 0)
            || selection?.Has(TlsTransport.Tcp, point) == true;
        var scheme = secure ? "https://" : "http://";
        var address = Bracketed(Name(settings, panel, host));
        var portPart = Port(port, secure ? SecurePort : PlainPort);
        return scheme + address + portPart + settings.Prefix + id + "?format=" + (mixed ? MixedFormat : XrayFormat);
    }

    /// <summary>
    /// Returns the mark of what a subscription hands out.
    /// </summary>
    public static string Revision(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..RevisionLength];
    }

    /// <summary>
    /// Returns the revision of a configuration link.
    /// </summary>
    public static string ConfigRevision(string link) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(link)));

    private static async Task HoldAsync(HttpContext context, SubscriptionSettings settings, IServiceScopeFactory scopes, string id)
    {
        var taking = HttpMethods.IsPost(context.Request.Method);
        if ((!taking && !HttpMethods.IsDelete(context.Request.Method)) || !Named(context, settings.Domains))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        var device = context.Request.Headers[DeviceHeader].ToString().Trim();
        if (device.Length is 0 or > MaxDevice)
        {
            await RefuseAsync(context, "no-device", $"the request names no device in {DeviceHeader}").ConfigureAwait(false);

            return;
        }

        var key = await KeyAsync(context).ConfigureAwait(false);
        if (key is null)
        {
            await RefuseAsync(context, "bad-key", "the body names no public key of a configuration").ConfigureAwait(false);

            return;
        }

        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var allowed = await services.GetRequiredService<ISubscriptionSource>()
            .HasKeyAsync(id, key, context.RequestAborted).ConfigureAwait(false);
        if (!allowed)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        var holds = services.GetRequiredService<DeviceHolds>();
        if (!taking)
        {
            holds.Drop(key, device);
            context.Response.StatusCode = StatusCodes.Status204NoContent;

            return;
        }

        var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        var answer = holds.Take(key, device, now);
        if (answer.IsHeld)
        {
            await context.Response.WriteAsJsonAsync(new HoldBody(answer.Until.ToUnixTimeSeconds()), context.RequestAborted)
                .ConfigureAwait(false);

            return;
        }

        context.Response.StatusCode = StatusCodes.Status409Conflict;
        await context.Response
            .WriteAsJsonAsync(new BusyBody("config-busy", Busy(context), answer.Since.ToUnixTimeSeconds()), context.RequestAborted)
            .ConfigureAwait(false);
    }

    private static async Task<string?> KeyAsync(HttpContext context)
    {
        try
        {
            var body = await context.Request.ReadFromJsonAsync<HoldRequest>(context.RequestAborted).ConfigureAwait(false);
            var key = body?.Key?.Trim();

            return Curve25519.IsKey(key) ? key : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Task RefuseAsync(HttpContext context, string code, string message)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;

        return context.Response.WriteAsJsonAsync(new { error = code, message }, context.RequestAborted);
    }

    private static string Busy(HttpContext context) =>
        context.Request.Headers.AcceptLanguage.ToString().StartsWith("ru", StringComparison.OrdinalIgnoreCase)
            ? "Этот конфиг уже подключён на другом устройстве"
            : "This configuration is already connected on another device";

    /// <summary>
    /// Returns the host a subscription address names: the first domain of the subscriptions, then of the panel, then
    /// the host given.
    /// </summary>
    public static string Name(SubscriptionSettings settings, PanelSettings panel, string host)
    {
        if (settings.Domains.Count > 0)
        {
            return settings.Domains[0];
        }

        return panel.Domains.Count > 0 ? panel.Domains[0] : host;
    }

    private static string Port(int port, int usual) =>
        port == usual ? string.Empty : ":" + port.ToString(CultureInfo.InvariantCulture);

    private static string Bracketed(string host) =>
        !host.StartsWith('[') && IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? "[" + host + "]"
            : host;

    private static bool Named(HttpContext context, IReadOnlyList<string> domains)
    {
        if (domains.Count == 0)
        {
            return true;
        }

        foreach (var domain in domains)
        {
            if (string.Equals(context.Request.Host.Host, domain, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var caller = context.Connection.RemoteIpAddress;

        return caller is not null && IPAddress.IsLoopback(caller);
    }
}
