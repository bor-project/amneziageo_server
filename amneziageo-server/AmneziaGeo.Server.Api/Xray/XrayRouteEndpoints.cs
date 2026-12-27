using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Xray;

internal static partial class XrayEndpoints
{
    private static void MapXrayRouting(IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/routing-entries/xray").RequireScope(Scopes.ManageRouting);
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (XrayFailure ex)
            {
                var code = ex.Code == "xray-forbidden" ? "xray-routing-admin" : ex.Code;
                return Problem(code);
            }
        });
        var size = new RequestSizeLimitAttribute(8192);
        group.MapGet("/choices", ChoicesAsync);
        group.MapGet("/preview", PreviewRoutingAsync);
        group.MapPost("/apply", ApplyRoutingAsync).WithMetadata(size);
        group.MapPost("/test", TestRoutingAsync).WithMetadata(size);
    }

    private static async Task<IResult> ChoicesAsync(XrayRouteService service, CancellationToken ct)
    {
        var choices = await service.ChoicesAsync(ct).ConfigureAwait(false);
        return Results.Ok(choices);
    }

    private static async Task<IResult> PreviewRoutingAsync(bool? enabled, XrayRouteService service, CancellationToken ct)
    {
        var preview = await service.PreviewAsync(enabled ?? true, ct).ConfigureAwait(false);
        return Results.Ok(preview);
    }

    private static async Task<IResult> ApplyRoutingAsync(XrayRouteApply request, XrayRouteService service, CancellationToken ct)
    {
        await service.ApplyAsync(request, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> TestRoutingAsync(XrayRouteTest request, XrayRouteService service, CancellationToken ct)
    {
        var answer = await service.TestAsync(request, ct).ConfigureAwait(false);
        return Results.Ok(answer);
    }
}
