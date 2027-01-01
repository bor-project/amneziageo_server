using AmneziaGeo.Server.Core.Panel;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Subscriptions;

public interface ISubscriptionGeo
{
    Task<SubscriptionGeoFiles?> ReadAsync(CancellationToken ct);
}

public interface ISubscriptionGeoDownloads
{
    Stream? Open(string revision, string kind);
}

public sealed record SubscriptionGeoFiles(
    string Revision,
    string[] IpKeys,
    string[] SiteKeys,
    DateTimeOffset Updated)
{
    public string Address(SubscriptionSettings settings, Uri httpsOrigin, string kind)
    {
        if (!httpsOrigin.IsAbsoluteUri || httpsOrigin.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("Expected an HTTPS subscription origin.");
        }

        if (!ValidRevision(Revision) || kind is not ("geoip" or "geosite"))
        {
            throw new ArgumentException("Invalid geo file.");
        }

        var origin = httpsOrigin.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return $"{origin}{settings.Prefix}geo/{Revision}/{kind}.dat";
    }

    public static bool ValidRevision(string? text) =>
        text is { Length: 64 } && text.All(char.IsAsciiHexDigitLower);
}

public static partial class SubscriptionAnswer
{
    public static bool IsGeo(PathString path, SubscriptionSettings settings) =>
        GeoPath(path, settings) is not null;

    private static (string Revision, string Kind)? GeoPath(PathString path, SubscriptionSettings settings)
    {
        var prefix = settings.Prefix + "geo/";
        if (path.Value is not { } value || !value.StartsWith(prefix, StringComparison.Ordinal)
            || value.Length != prefix.Length + 64 + "/geoip.dat".Length
                && value.Length != prefix.Length + 64 + "/geosite.dat".Length)
        {
            return null;
        }

        var revision = value.Substring(prefix.Length, 64);
        var tail = value[(prefix.Length + 64)..];
        if (!SubscriptionGeoFiles.ValidRevision(revision) || tail is not ("/geoip.dat" or "/geosite.dat"))
        {
            return null;
        }

        return (revision, tail[1..^4]);
    }

    private static async Task WriteGeoAsync(
        HttpContext context,
        SubscriptionSettings settings,
        IServiceScopeFactory scopes,
        (string Revision, string Kind) geo)
    {
        var request = context.Request;
        var response = context.Response;
        if (!request.IsHttps || request.QueryString.HasValue || !Named(context, settings.Domains))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var head = HttpMethods.IsHead(request.Method);
        if (!head && !HttpMethods.IsGet(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers.Allow = "GET, HEAD";
            return;
        }

        using var scope = scopes.CreateScope();
        var downloads = scope.ServiceProvider.GetService<ISubscriptionGeoDownloads>();
        using var file = downloads?.Open(geo.Revision, geo.Kind);
        if (file is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var tag = $"{geo.Revision}-{geo.Kind}";
        response.Headers.ETag = $"\"{tag}\"";
        response.Headers.CacheControl = "public, max-age=31536000, immutable";
        response.Headers.XContentTypeOptions = "nosniff";
        if (Matches(request, tag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.ContentType = "application/octet-stream";
        response.ContentLength = file.Length;
        if (!head)
        {
            await file.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
