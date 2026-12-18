using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Updates;
using Microsoft.AspNetCore.Http.Features;

namespace AmneziaGeo.Server.Api.ClientUpdates;

/// <summary>
/// The routes the releases of the client are set up and filled through.
/// </summary>
public static class ClientUpdateEndpoints
{
    /// <summary>
    /// Maps the routes of the releases of the client.
    /// </summary>
    public static IEndpointRouteBuilder MapClientUpdates(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        var group = routes.MapGroup("/api/client-updates").RequireScope(Scopes.ManageClientUpdates);
        group.MapGet("/", ReadAsync);
        group.MapPut("/", SaveAsync).NotifyPeers("updates").Recheck(ServiceChecks.Updates);
        group.MapPost("/check", CheckAsync).Recheck(ServiceChecks.Updates);
        var synchronization = group.MapGroup("/sync").NotifyPeers("updates").Recheck(ServiceChecks.Updates);
        synchronization.MapReleaseSync();
        var releases = group.MapGroup(string.Empty).NotifyPeers("updates");
        releases.MapGet("/releases", (int page, int size, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub => Results.Ok(await hub.ListAsync(page > 0 ? page : 1, size > 0 ? size : 20, ct).ConfigureAwait(false))));
        releases.MapPost("/releases", (ReleaseDraft draft, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub => Results.Ok(await hub.CreateAsync(draft, ct).ConfigureAwait(false))));
        releases.MapGet("/releases/{tag}", (string tag, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub => Results.Ok(await hub.ReadAsync(tag, ct).ConfigureAwait(false))));
        releases.MapPatch("/releases/{tag}", (string tag, ReleaseChange change, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub => Results.Ok(await hub.ChangeAsync(tag, change, ct).ConfigureAwait(false))));
        releases.MapDelete("/releases/{tag}", (string tag, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub =>
            {
                await hub.DeleteAsync(tag, ct).ConfigureAwait(false);

                return Results.NoContent();
            }));
        releases.MapPut("/releases/{tag}/files/{name}", (string tag, string name, string? from, HttpContext http, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub =>
            {
                Unbound(http);

                return Results.Ok(await hub.PutFileAsync(tag, name, http.Request.Body, from, ct).ConfigureAwait(false));
            }));
        releases.MapDelete("/releases/{tag}/files/{name}", (string tag, string name, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub => Results.Ok(await hub.DropFileAsync(tag, name, ct).ConfigureAwait(false))));
        releases.MapPost("/releases/{tag}/archive", (string tag, HttpContext http, ClientUpdateServer server, CancellationToken ct) =>
            AnswerAsync(server, async hub =>
            {
                Unbound(http);

                return Results.Ok(await hub.ImportAsync(tag, http.Request.Body, ct).ConfigureAwait(false));
            }));

        return routes;
    }

    private static async Task<IResult> ReadAsync(
        ClientUpdateStore store,
        ClientUpdateState state,
        ClientUpdateServer server,
        PanelSettings panel,
        HttpContext http,
        CancellationToken ct)
    {
        var settings = await store.ReadAsync(ct).ConfigureAwait(false);

        return Results.Ok(ClientUpdateAnswers.Settings(settings, state, await StatusAsync(server, ct).ConfigureAwait(false), panel, http.Request.Host.Host));
    }

    private static async Task<IResult> SaveAsync(
        ClientUpdateRequest request,
        ClientUpdateStore store,
        ClientUpdateServer server,
        ClientUpdateState state,
        IReleaseSettingsHost settingsHost,
        ReleaseSyncState sync,
        PanelSettings panel,
        HttpContext http,
        CancellationToken ct)
    {
        if (!sync.Start())
        {
            return ReleaseSyncConfiguration.Busy();
        }

        try
        {
            var held = await store.ReadAsync(ct).ConfigureAwait(false);
            var draft = ClientUpdateAnswers.Draft(request, held);
            if (draft.Own && draft.Path.Length == 0)
            {
                draft = draft with { Path = PanelDefaults.FreshPath() };
            }

            if (draft.Own && draft.Token.Length == 0)
            {
                draft = draft with { Token = UpdateToken.Make() };
            }

            if (await settingsHost.ApplyAsync(draft, ct).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            var saved = await store.SaveAsync(draft, CancellationToken.None).ConfigureAwait(false);
            sync.Invalidate();
            var status = await StatusAsync(server, ct).ConfigureAwait(false);
            var answer = ClientUpdateAnswers.Settings(saved, state, status, panel, http.Request.Host.Host);
            return Results.Ok(answer);
        }
        finally
        {
            sync.Finish();
        }
    }

    // Asks the service apart now and answers as a read does.
    private static async Task<IResult> CheckAsync(
        ClientUpdateStore store,
        ClientUpdateState state,
        ClientUpdateServer server,
        PanelSettings panel,
        HttpContext http,
        CancellationToken ct)
    {
        var settings = await store.ReadAsync(ct).ConfigureAwait(false);
        var status = settings.Own
            ? await StatusAsync(server, ct).ConfigureAwait(false)
            : await server.CheckAsync(ct).ConfigureAwait(false);

        return Results.Ok(ClientUpdateAnswers.Settings(settings, state, status, panel, http.Request.Host.Host));
    }

    // Returns what the store says about itself, null while the releases are off or it does not answer.
    private static async Task<StoreStatus?> StatusAsync(ClientUpdateServer server, CancellationToken ct)
    {
        if (server.Hub is not { } hub)
        {
            return null;
        }

        try
        {
            return await hub.StatusAsync(ct).ConfigureAwait(false);
        }
        catch (ReleaseRefused)
        {
            return null;
        }
    }

    private static async Task<IResult> AnswerAsync(ClientUpdateServer server, Func<IReleaseHub, Task<IResult>> answer)
    {
        if (server.Hub is not { } hub)
        {
            return Results.Json(new UpdateFailure("updates-off", "the releases of the client are not served"), statusCode: StatusCodes.Status409Conflict);
        }

        try
        {
            return await answer(hub).ConfigureAwait(false);
        }
        catch (ReleaseRefused refused)
        {
            return Results.Json(new UpdateFailure(refused.Code, refused.Message, refused.File), statusCode: refused.Status);
        }
    }

    // Lets a body of any size in: the store bounds it itself.
    private static void Unbound(HttpContext context)
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = null;
        }
    }
}
