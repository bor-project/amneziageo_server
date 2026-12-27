using System.Buffers;
using System.Text.Json;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Services;

internal static class HelloEndpoint
{
    internal const string Path = "/api/hello";
    private const int TicketLimit = 4096;
    private const int ServiceLimit = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };

    internal static void Map(IEndpointRouteBuilder routes)
    {
        var limit = new RequestSizeLimitAttribute(TicketLimit);
        routes.MapPost(Path, PanelAsync).WithMetadata(limit);
        routes.MapPost(XrayHelloLinks.LegacyPath, PanelAsync).WithMetadata(limit);
    }

    internal static async Task ServiceAsync(
        HttpContext context,
        AnswerSlots slots,
        Func<HelloRequest, Task> awg,
        RequestDelegate? panel,
        ILogger logger)
    {
        var ct = context.RequestAborted;
        await slots.AnswerAsync(DispatchAsync, ct).ConfigureAwait(false);
        if (panel is not null && context.Features.Get<XrayHelloRequest>() is not null)
        {
            await panel(context).ConfigureAwait(false);
        }

        async Task DispatchAsync()
        {
            var message = await ReadAsync(context, ServiceLimit, logger).ConfigureAwait(false);
            if (message?.Awg is { } request)
            {
                await awg(request).ConfigureAwait(false);
            }
            else if (message?.Xray is { } ticket)
            {
                if (panel is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                context.Features.Set(ticket);
            }
        }
    }

    private static async Task<IResult> PanelAsync(
        HttpContext context,
        XrayHelloOffer hello,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        XrayHelloOffer.SetHeaders(context);
        var request = context.Features.Get<XrayHelloRequest>();
        if (request is null)
        {
            var logger = loggers.CreateLogger("HelloEndpoint");
            var message = await ReadAsync(context, TicketLimit, logger).ConfigureAwait(false);
            if (message is null)
            {
                return Results.Empty;
            }
            request = message.Xray;
        }
        if (request is null)
        {
            return Results.NotFound();
        }
        return await hello.OfferAsync(context, request, ct).ConfigureAwait(false);
    }

    private static async Task<Message?> ReadAsync(
        HttpContext context,
        int limit,
        ILogger logger)
    {
        var request = context.Request;
        if (request.ContentLength > limit)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return null;
        }

        var capacity = limit + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        var ct = context.RequestAborted;
        try
        {
            var destination = buffer.AsMemory(0, capacity);
            var length = await request.Body.ReadAtLeastAsync(destination, capacity, false, ct).ConfigureAwait(false);
            if (length > limit)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return null;
            }

            var bytes = buffer.AsMemory(0, length);
            var body = JsonSerializer.Deserialize<JsonElement>(bytes.Span, Json);
            if (body.ValueKind == JsonValueKind.Object)
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var field in body.EnumerateObject())
                {
                    if (!names.Add(field.Name))
                    {
                        return await InvalidAsync().ConfigureAwait(false);
                    }
                }
                if (!names.Contains("ticket"))
                {
                    var token = body.Deserialize<HelloRequest>(Json);
                    return new Message(token, null);
                }
                if (length > TicketLimit)
                {
                    context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    return null;
                }
                if (names.Contains("key") || names.Contains("proof") || names.Contains("time") || names.Contains("says"))
                {
                    return await InvalidAsync().ConfigureAwait(false);
                }
                if (!request.HasJsonContentType())
                {
                    context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                    return null;
                }
                var ticket = body.Deserialize<XrayHelloRequest>(Json);
                return new Message(null, ticket);
            }
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Invalid hello document");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        return await InvalidAsync().ConfigureAwait(false);

        async Task<Message?> InvalidAsync()
        {
            var failure = new HelloFailure("bad-request", "the body is not a hello request");
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(failure, Json, ct).ConfigureAwait(false);
            return null;
        }
    }

    private sealed record Message(HelloRequest? Awg, XrayHelloRequest? Xray);
}
