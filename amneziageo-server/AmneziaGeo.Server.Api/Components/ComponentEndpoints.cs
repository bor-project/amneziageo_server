using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Routing.Host;

namespace AmneziaGeo.Server.Api.Components;

internal static class ComponentEndpoints
{
    public static IEndpointRouteBuilder MapComponents(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/components").RequireScope(Scopes.ReadState);
        group.MapGet("", ReadAsync);
        group.MapPost("/{role}/{action}", ChangeAsync).RequireScope(Scopes.ManageAccess).Recheck(ServiceChanges.Components);

        return routes;
    }

    private static async Task<IResult> ReadAsync(ComponentRuntime runtime, ILogger<ComponentRuntime> logger, CancellationToken ct)
    {
        try
        {
            return Results.Ok(await runtime.ReadAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (Unavailable(ex, ct))
        {
            logger.LogWarning(ex, "Component status is unavailable");

            return Refuse("components-unavailable", "component status is unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ChangeAsync(
        string role, string action, HttpContext http, ComponentRuntime runtime, ILogger<ComponentRuntime> logger, CancellationToken ct)
    {
        if (!ComponentCatalog.Known(role) || action is not ("start" or "stop"))
        {
            return Refuse("component-missing", "there is no such component or action", StatusCodes.Status404NotFound);
        }

        var caller = http.Caller()!;
        if (role == "updates" && !caller.Holds(Scopes.ManageClientUpdates))
        {
            return Refuse("forbidden", "the account does not hold " + Scopes.ManageClientUpdates, StatusCodes.Status403Forbidden);
        }

        try
        {
            var run = action == "start";
            var status = await runtime.ChangeAsync(role, run, ct).ConfigureAwait(false);
            if (!status.Installed)
            {
                return Refuse("component-missing", "the component is not installed", StatusCodes.Status404NotFound);
            }

            if (status.Kind == "local")
            {
                return Refuse("component-managed-by-panel", "the component is managed by the panel", StatusCodes.Status409Conflict);
            }

            if (status.State != ComponentRuntime.Desired(run))
            {
                return Refuse("component-change-failed", "the component did not reach the requested state", StatusCodes.Status409Conflict);
            }

            logger.LogInformation("Component {Role}: {Action} by {User}", role, action, caller.Name);

            return Results.Ok(status);
        }
        catch (ComponentChangeException ex)
        {
            logger.LogWarning(ex, "Component {Role} could not {Action}", role, action);

            return Refuse("component-change-failed", "the component did not reach the requested state", StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (Unavailable(ex, ct))
        {
            logger.LogWarning(ex, "Component {Role} control is unavailable", role);

            return Refuse("components-unavailable", "component control is unavailable", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool Unavailable(Exception error, CancellationToken ct) =>
        error is HostNetworkException or JsonException or IOException or HttpRequestException or InvalidOperationException
        || error is OperationCanceledException && !ct.IsCancellationRequested;

    private static IResult Refuse(string code, string message, int status) =>
        Results.Json(new Failure(code, message), statusCode: status);
}
