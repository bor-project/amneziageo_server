using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

internal static class FederationEndpoints
{
    internal static void MapFederation(this IEndpointRouteBuilder routes)
    {
        var admin = routes.MapGroup("/api/federation").RequireScope(Scopes.ManageAccess).RequireScope(Scopes.ManageRouting);
        admin.MapGet("/roles", RolesAsync);
        admin.MapGet("/peers", ListAsync);
        admin.MapPost("/invitations", InviteAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        admin.MapPost("/inspect", InspectAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        admin.MapPost("/peers", PairAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        admin.MapDelete("/peers/{serverId:guid}", RemoveAsync);
        admin.MapPost("/peers/{serverId:guid}/refresh", RefreshAsync);

        routes.MapFederationExchange();
    }

    private static async Task<IResult> RolesAsync(IFederationAvailability roles, CancellationToken ct) =>
        Results.Ok(await roles.ReadAsync(ct).ConfigureAwait(false));

    private static async Task<IResult> ListAsync(FederationStore store, FederationSync sync, CancellationToken ct) =>
        Results.Ok((await store.ListExchangeAsync(ct).ConfigureAwait(false)).Select(sync.Answer).ToArray());

    private static async Task<IResult> InviteAsync(
        FederationInvitationRequest request, HttpContext http, FederationPairing pairing, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        return (await pairing.InviteAsync(request, ct).ConfigureAwait(false)).Answer();
    }

    private static async Task<IResult> InspectAsync(
        FederationInspectRequest request, HttpContext http, FederationPairing pairing, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        return (await pairing.InspectAsync(request, ct).ConfigureAwait(false)).Answer();
    }

    private static async Task<IResult> PairAsync(
        FederationPairRequest request, HttpContext http, FederationPairing pairing, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        return (await pairing.PairAsync(request, ct).ConfigureAwait(false)).Answer();
    }

    private static async Task<IResult> RemoveAsync(
        Guid serverId, FederationStore store, FederationOperations operations, CancellationToken ct)
    {
        using var hold = operations.TryHold(serverId);
        if (hold is null)
        {
            return Busy();
        }

        await store.RevokePeerAsync(serverId, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> RefreshAsync(
        Guid serverId, FederationStore store, FederationOperations operations, FederationSync sync, CancellationToken ct)
    {
        using var hold = operations.TryHold(serverId);
        if (hold is null)
        {
            return Busy();
        }

        var state = await store.FindExchangeAsync(serverId, ct).ConfigureAwait(false);
        if (state is null)
        {
            return Results.NotFound();
        }

        if (state.Credentials is null)
        {
            return Refuse(409, "federation-link-upgrade", "pair the servers again with a fresh invitation");
        }

        var refreshed = await sync.RefreshAsync(state, ct).ConfigureAwait(false);
        return refreshed is null ? Results.NotFound() : Results.Ok(sync.Answer(refreshed));
    }

    private static IResult Busy() =>
        Refuse(409, "federation-busy", "another operation for this server is in progress");

    private static IResult Refuse(int status, string error, string message) =>
        Results.Json(new Failure(error, message), statusCode: status);
}

internal sealed class FederationAvailability(ComponentRuntime components, ILogger<FederationAvailability> logger) : IFederationAvailability
{
    public async Task<string[]> ReadAsync(CancellationToken ct)
    {
        try
        {
            var catalog = await components.ReadAsync(ct).ConfigureAwait(false);
            return
            [
                "amnezia",
                .. catalog.Updates.Installed ? new[] { "updates" } : [],
                .. catalog.Subscriptions.Installed ? new[] { "subscriptions" } : [],
                .. catalog.Configs.Installed ? new[] { "configs" } : [],
            ];
        }
        catch (Exception ex) when (ex is HostNetworkException or JsonException or IOException or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Federation component status is unavailable");
            return ["amnezia"];
        }
    }

    public async Task<bool> SupportsAsync(FederationRole[] roles, CancellationToken ct) =>
        roles.All(one => one.Role == "amnezia")
        || Supports(roles, await ReadAsync(ct).ConfigureAwait(false));

    private static bool Supports(FederationRole[] roles, string[] available) =>
        roles.All(one => available.Contains(one.Role, StringComparer.Ordinal));
}
