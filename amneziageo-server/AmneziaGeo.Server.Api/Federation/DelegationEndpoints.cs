using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Auth;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

internal static class DelegationEndpoints
{
    internal static void AddPersonalDelegation(this IServiceCollection services)
    {
        services.AddSingleton<DelegationSignal>();
        services.AddSingleton<IFederationCatalogListener, DelegationListener>();
        services.AddSingleton<DelegationGate>();
        services.AddSingleton<DelegationCatalog>();
        services.AddSingleton<PersonalDelegation>();
        services.AddScoped<InterfaceGrants>();
        services.AddScoped<DelegationQueue>();
        services.AddScoped<DelegatedFiles>();
        services.AddScoped<DelegatedBindingsHost>();
        services.AddScoped<IPersonalExchange, PersonalExchange>();
        services.AddScoped<IPersonalReceiver, PersonalReceiver>();
        services.AddHostedService<DelegationWorker>();
    }

    internal static void MapPersonalDelegation(this IEndpointRouteBuilder routes)
    {
        routes.MapPersonalExchange();
        var admin = routes.MapGroup("/api/federation/peers/{serverId:guid}/personal")
            .RequireScope(Scopes.ManageAccess).RequireScope(Scopes.ManageRouting).RequireScope(Scopes.ManageClients);
        admin.MapGet("/", ReadAsync);
        const int maxEditBytes = 128 * 1024;
        var limit = new RequestSizeLimitAttribute(maxEditBytes);
        admin.MapPut("/", SaveAsync).WithMetadata(limit);
        routes.MapPost("/api/personal/refresh", RefreshAsync).RequireScope(Scopes.ManageClients);
    }

    private static async Task<IResult> RefreshAsync(PersonalDelegation service, CancellationToken ct)
    {
        await service.RunAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context,
        Guid serverId,
        InterfaceGrants grants,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var view = await grants.ReadAsync(serverId, ct).ConfigureAwait(false);
        return view is null ? Results.NotFound() : Results.Ok(view);
    }

    private static async Task<IResult> SaveAsync(
        HttpContext context,
        Guid serverId,
        GrantEdit edit,
        InterfaceGrants grants,
        IAuditLog audit,
        TimeProvider time,
        ILogger<InterfaceGrants> logger,
        CancellationToken ct)
    {
        if (!context.Request.IsHttps || context.Caller() is not { } caller)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        try
        {
            await grants.SaveAsync(serverId, edit, ct).ConfigureAwait(false);
        }
        catch (PanelFault ex)
        {
            logger.LogDebug(ex, "Rejected personal interface selection for {PeerId}", serverId);
            return ex.Result();
        }

        var now = time.GetUtcNow();
        var subject = serverId.ToString("D");
        var detail = $"Selected interfaces: {edit.Selected.Length}";
        var address = context.Address();
        await audit.WriteAsync(now, caller.Id, caller.Scheme, "federation.personal", subject, detail, address, ct)
            .ConfigureAwait(false);
        return Results.NoContent();
    }
}
