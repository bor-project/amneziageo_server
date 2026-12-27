using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Xray;

internal static partial class XrayEndpoints
{
    private static void MapXrayInterfaces(IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/interfaces/xray");
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (XrayFailure ex)
            {
                return Problem(ex.Code);
            }
        });

        group.MapGet("/", ListAsync).RequireScope(Scopes.ReadState);
        var writes = group.MapGroup("").RequireScope(Scopes.ManageInterfaces);
        var size = new RequestSizeLimitAttribute(64 * 1024);
        writes.MapPost("/preview", PreviewAsync).WithMetadata(size);
        writes.MapPost("/apply", ApplyAsync).WithMetadata(size).AddEndpointFilter(PublishSubscriptionChangeAsync).Recheck(ServiceChanges.Subscriptions);
        writes.MapPost("/{id:guid}/retry", RetryAsync).AddEndpointFilter(PublishSubscriptionChangeAsync).Recheck(ServiceChanges.Subscriptions);
        MapXrayConfigurations(group);
    }

    private static async Task<IResult> ListAsync(HttpContext context, XrayInterfaceService service, CancellationToken ct)
    {
        var manager = context.Caller()?.Holds(Scopes.ManageInterfaces) == true;
        var list = await service.ListAsync(manager, ct).ConfigureAwait(false);
        return Results.Ok(list);
    }

    private static async Task<IResult> PreviewAsync(XrayInterfaceRequest request, XrayInterfaceService service, CancellationToken ct)
    {
        var preview = await service.PreviewAsync(request, ct).ConfigureAwait(false);
        return Results.Ok(preview);
    }

    private static async Task<IResult> ApplyAsync(
        XrayInterfaceRequest request,
        XrayInterfaceService service,
        XrayRouteSignal routing,
        CancellationToken ct)
    {
        var result = await service.ApplyAsync(request, ct).ConfigureAwait(false);
        routing.Changed();
        return Results.Ok(result);
    }

    private static async Task<IResult> RetryAsync(Guid id, XrayInterfaceService service, XrayRouteSignal routing, CancellationToken ct)
    {
        var result = await service.RetryAsync(id, ct).ConfigureAwait(false);
        routing.Changed();
        return Results.Ok(result);
    }
}
