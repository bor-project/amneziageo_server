using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Xray;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record AdoptionKey(string Protocol, string Id);

internal sealed record AdoptionRequest(
    AdoptionKey[] Profiles,
    Guid? OwnerId = null,
    string? OwnerName = null,
    Guid? DeviceId = null,
    string? DeviceName = null,
    string? Confirmation = null);

internal sealed record AdoptionCandidate(
    string Protocol,
    string Id,
    string ClientId,
    string Name,
    string Server,
    string InterfaceName,
    string InterfaceId,
    string? Conflict,
    string LinkEffect,
    string Access,
    string History);

internal sealed record AdoptionTarget(string Protocol, string Server, string InterfaceName);

internal sealed record AdoptionReview(
    string Confirmation,
    string OwnerName,
    string DeviceName,
    AdoptionCandidate[] Profiles,
    AdoptionTarget[] Automatic,
    bool RestartXray);

internal sealed record AdoptionResult(Guid OwnerId, Guid DeviceId);

internal static class PersonalAdoptionEndpoints
{
    internal static void MapAdoption(this RouteGroupBuilder writing)
    {
        var group = writing.MapGroup("/adoption");
        group.MapGet("", ListAsync);
        group.MapPost("/preview", PreviewAsync);
        group.MapPost("/apply", ApplyAsync).AddEndpointFilter(ProfileAdmissionSync.RefreshAsync)
            .NotifyPeers("amnezia", "subscriptions");
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        PersonalAdoption service,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var candidates = await service.ListAsync(ct).ConfigureAwait(false);
        var answer = new { candidates };
        return Results.Ok(answer);
    }

    private static async Task<IResult> PreviewAsync(
        AdoptionRequest request,
        PersonalAdoption service,
        CancellationToken ct)
    {
        var result = await service.PreviewAsync(request, ct).ConfigureAwait(false);
        return Results.Ok(result);
    }

    private static async Task<IResult> ApplyAsync(
        AdoptionRequest request,
        PersonalAdoption service,
        ILogger<PersonalAdoption> logger,
        CancellationToken ct)
    {
        try
        {
            var result = await service.ApplyAsync(request, ct).ConfigureAwait(false);
            return Results.Ok(result);
        }
        catch (XrayFailure ex)
        {
            logger.LogWarning(ex, "Xray rejected the profile assignment");
            throw PanelFault.Adoption("unavailable");
        }
    }
}
