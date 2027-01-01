using System.Buffers.Text;
using System.Globalization;
using System.Text;
using AmneziaGeo.Server.Core.Panel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace AmneziaGeo.Server.Subscriptions;

public static partial class SubscriptionAnswer
{
    private const string InstallationHeader = "X-AmneziaGeo-Installation";
    private const string NameHeader = "X-AmneziaGeo-Device-Name";
    private const string VersionHeader = "X-AmneziaGeo-Version";

    private sealed record PersonalRoute(Guid Subscription, PersonalDownload? Download = null, bool Applied = false, bool Usage = false);

    public static bool IsPersonal(PathString path, SubscriptionSettings settings) =>
        PersonalPath(path, settings) is not null;

    public static string PersonalRoot(SubscriptionSettings settings, Guid id) =>
        $"{settings.Prefix}personal/{id:D}";

    private static PersonalRoute? PersonalPath(PathString path, SubscriptionSettings settings)
    {
        var prefix = settings.Prefix + "personal/";
        if (path.Value is not { } value || !value.StartsWith(prefix, StringComparison.Ordinal)
            || value.Length > prefix.Length + 166)
        {
            return null;
        }

        var parts = value[prefix.Length..].Split('/');
        if (!Guid.TryParseExact(parts[0], "D", out var id) || id == Guid.Empty)
        {
            return null;
        }

        if (parts.Length == 1)
        {
            return new PersonalRoute(id);
        }

        if (parts is [_, "usage"])
        {
            return new PersonalRoute(id, Usage: true);
        }

        if (parts is [_, "applied"])
        {
            return new PersonalRoute(id, Applied: true);
        }

        var kind = parts switch
        {
            [_, _, _, _] => PersonalDownloadKind.Configuration,
            [_, _, _, _, "routes"] => PersonalDownloadKind.Routes,
            [_, _, _, _, "catalog"] => PersonalDownloadKind.RoutingCatalog,
            _ => default(PersonalDownloadKind?),
        };
        if (kind is null || !Guid.TryParseExact(parts[1], "D", out var profile) || profile == Guid.Empty
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            || generation < 1 || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigitLower))
        {
            return null;
        }

        var download = new PersonalDownload(profile, generation, parts[3]) { Kind = kind.Value };
        return new PersonalRoute(id, download);
    }

    private static async Task WritePersonalAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        PersonalRoute route)
    {
        var response = context.Response;
        response.Headers.CacheControl = "private, no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.Vary = DeviceVary + ", Authorization, " + InstallationHeader;
        var request = context.Request;
        var input = PersonalInput(request, route);
        if (input is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!route.Usage && !route.Applied && route.Download is null && HttpMethods.IsHead(request.Method)
            && request.Headers.IfNoneMatch.Count != 0 && FindChanges(scopes) is { } changes)
        {
            await changes.WatchAsync(context, ReadRevisionAsync).ConfigureAwait(false);
            return;
        }

        var result = await ReadAsync(context.RequestAborted).ConfigureAwait(false);
        response.StatusCode = result.Status;
        if (result.Body is not { } body)
        {
            return;
        }

        if (route.Usage)
        {
            response.ContentType = "application/json; charset=utf-8";
            await response.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (route.Download is { Kind: PersonalDownloadKind.Routes or PersonalDownloadKind.RoutingCatalog } download)
        {
            response.Headers.ETag = $"\"{download.Revision}\"";
            if (download.Kind == PersonalDownloadKind.RoutingCatalog && Matches(request, download.Revision))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            response.ContentType = "application/json; charset=utf-8";
            if (!HttpMethods.IsHead(request.Method))
            {
                await response.WriteAsync(body, context.RequestAborted).ConfigureAwait(false);
            }
            return;
        }

        if (route.Download is not null)
        {
            await WriteConfigLinkAsync(context, body, true).ConfigureAwait(false);
            return;
        }

        var personal = settings with { Title = string.Empty };
        await WriteSetBodyAsync(context, body, personal, MixedFormat).ConfigureAwait(false);

        async Task<string?> ReadRevisionAsync(CancellationToken ct)
        {
            var current = await ReadAsync(ct).ConfigureAwait(false);
            response.StatusCode = current.Status;
            return current.Body is { } content ? Revision(content) : null;
        }

        async Task<PersonalResponse> ReadAsync(CancellationToken ct)
        {
            var scope = scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var source = scope.ServiceProvider.GetService<IPersonalSubscriptionSource>();
            return source is null
                ? new PersonalResponse(StatusCodes.Status404NotFound)
                : await source.ReadAsync(input, settings, ct).ConfigureAwait(false);
        }
    }

    private static PersonalRequest? PersonalInput(HttpRequest request, PersonalRoute route)
    {
        var headers = request.Headers;
        var selection = Single(request.Query["protocol"]);
        var protocol = PersonalSelection.Parse(selection);
        var count = protocol.HasValue ? 2 : 1;
        if (request.Query.Count != count || Single(request.Query["format"]) != MixedFormat
            || ReadPersonalAccess(request, route.Subscription) is not { } access)
        {
            return null;
        }

        var name = default(string);
        var confirmation = default(PersonalConfirmation);
        if (route.Usage)
        {
            if (!HttpMethods.IsGet(request.Method))
            {
                return null;
            }
        }
        else if (route.Applied)
        {
            var version = Single(headers[VersionHeader]);
            if (!HttpMethods.IsPost(request.Method)
                || !long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1
                || Single(headers.IfMatch) is not { Length: 34 } tag || tag[0] != '"' || tag[^1] != '"')
            {
                return null;
            }

            confirmation = new PersonalConfirmation(number, tag[1..^1]);
        }
        else if (!HttpMethods.IsHead(request.Method) && !HttpMethods.IsGet(request.Method))
        {
            return null;
        }
        else if (route.Download is null && HttpMethods.IsGet(request.Method) && headers.ContainsKey(NameHeader))
        {
            if (Single(headers[NameHeader]) is not { Length: > 0 and <= 684 } encoded || !Base64Url.IsValid(encoded))
            {
                return null;
            }

            var bytes = Base64Url.DecodeFromChars(encoded);
            name = Encoding.UTF8.GetString(bytes);
            if (name.Contains('\uFFFD'))
            {
                return null;
            }
        }

        return access with
        {
            Name = name,
            Download = route.Download,
            Confirmation = confirmation,
            Usage = route.Usage,
            Protocol = protocol
        };
    }

    public static PersonalRequest? ReadPersonalAccess(HttpRequest request, Guid subscription)
    {
        var host = request.Host.Host;
        var headers = request.Headers;
        if (!request.IsHttps || host.Length == 0
            || Single(headers.Authorization) is not { Length: 71 } authorization
            || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || Single(headers[InstallationHeader]) is not { Length: 64 } installation)
        {
            return null;
        }

        var raw = Single(headers[DeviceHeader]);
        var hardware = NormalizeDevice(raw);
        if (hardware is null)
        {
            return null;
        }

        var token = authorization[7..];
        return new PersonalRequest(subscription, host, token, hardware, installation, null, null, null);
    }

    private static string? Single(StringValues values) => values.Count == 1 ? values[0] : null;
}
