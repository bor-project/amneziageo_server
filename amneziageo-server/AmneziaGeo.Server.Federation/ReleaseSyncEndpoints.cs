using AmneziaGeo.Server.Updates;

namespace AmneziaGeo.Server.Api.Federation;

internal static class ReleaseSyncEndpoints
{
    internal static void MapStandaloneReleaseSync(
        this WebApplication app,
        string prefix,
        string token)
    {
        var path = prefix.Trim('/');
        var route = path.Length == 0 ? "/sync" : $"/{path}/sync";
        var group = app.MapGroup(route);
        group.AddEndpointFilter(async (request, next) =>
        {
            if (!UpdateToken.Holds(request.HttpContext, token))
            {
                return Results.Unauthorized();
            }

            return await next(request).ConfigureAwait(false);
        });
        group.MapReleaseSync();
    }

    internal static void MapReleaseSync(this RouteGroupBuilder group)
    {
        group.MapGet("", StatusAsync);
        group.MapPut("", ChangeAsync);
        group.MapPost("", RunAsync);
        group.MapPost("/defaults", (ReleaseSyncConfiguration configuration, FederationReleaseRunner runner, CancellationToken ct) =>
            ConfigureAsync(configuration, runner, null, false, ct));
        group.MapPost("/restore", (ReleaseSyncConfiguration configuration, FederationReleaseRunner runner, CancellationToken ct) =>
            ConfigureAsync(configuration, runner, null, true, ct));
    }

    private static async Task<IResult> StatusAsync(FederationReleaseRunner runner, CancellationToken ct)
    {
        var status = await runner.StatusAsync(ct).ConfigureAwait(false);
        return Results.Ok(status);
    }

    private static async Task<IResult> RunAsync(FederationReleaseRunner runner, CancellationToken ct)
    {
        await runner.RunAsync(false, ct).ConfigureAwait(false);
        return await StatusAsync(runner, ct).ConfigureAwait(false);
    }

    private static Task<IResult> ChangeAsync(
        ReleaseSyncSetting update,
        ReleaseSyncConfiguration configuration,
        FederationReleaseRunner runner,
        CancellationToken ct) =>
        ConfigureAsync(configuration, runner, update, false, ct);

    private static async Task<IResult> ConfigureAsync(
        ReleaseSyncConfiguration configuration,
        FederationReleaseRunner runner,
        ReleaseSyncSetting? update,
        bool restore,
        CancellationToken ct)
    {
        var problem = await configuration.ChangeAsync(update, restore, ct).ConfigureAwait(false);
        return problem ?? await StatusAsync(runner, ct).ConfigureAwait(false);
    }
}
