using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class PanelFault : Exception
{
    internal string Code { get; }
    internal int Status { get; }

    /// <summary>
    /// ctor
    /// </summary>
    private PanelFault(
        string code,
        string message,
        int status = StatusCodes.Status409Conflict)
        : base(message)
    {
        Code = code;
        Status = status;
    }

    internal static PanelFault Adoption(string reason) =>
        new($"personal-adoption-{reason}", "Check the selected profiles and review the plan.");

    internal static PanelFault Missing() =>
        new("personal-missing", "Client or device not found.", StatusCodes.Status404NotFound);

    internal static PanelFault Changed() => new("personal-changed", "Settings changed. Reload the page.");
    internal static PanelFault RemoteAdmission() =>
        new("profile-access-remote", "A linked server does not support connection checks.");
    internal static PanelFault RemoteRelease() =>
        new("profile-access-release", "Access on a linked server has not been revoked yet.");
    internal static PanelFault ApplyFailed() =>
        new("profile-access-pending", "Connection settings could not be applied.", StatusCodes.Status503ServiceUnavailable);
    internal static PanelFault Duplicate() => new("personal-duplicate", "Choose a different name.");
    internal static PanelFault Stale() => new("personal-stale", "Review the updated assignments.");
    internal static PanelFault Blocked() => new("personal-blocked", "Device admission is blocked.");
    internal static PanelFault Limit() => new("personal-limit", "The device limit has been reached.");
    internal static PanelFault Unavailable() => new("personal-unavailable", "Subscription link unavailable.");
    internal static PanelFault Invalid() =>
        new("personal-invalid", "Check client settings, interfaces and priorities.", StatusCodes.Status400BadRequest);

    internal static PanelFault From(AccessOutcome outcome) => outcome switch
    {
        AccessOutcome.NotFound => Missing(),
        AccessOutcome.LimitReached => Limit(),
        AccessOutcome.Blocked => Blocked(),
        _ => Invalid(),
    };

    internal IResult Result()
    {
        var failure = new Failure(Code, Message);
        return Results.Json(failure, statusCode: Status);
    }
}

internal static class PersonalPanelEndpoints
{
    internal static void AddPersonalPanel(this IServiceCollection services)
    {
        services.AddScoped<PersonalPanelCatalog>();
        services.TryAddSingleton<ProfileAccessChanges>();
        services.TryAddScoped<ProfileAdmission>();
        services.AddScoped<PersonalPanelReader>();
        services.AddScoped<PersonalPanelPlanner>();
        services.AddScoped<PersonalPanelEditor>();
        services.AddScoped<PersonalDeviceEditor>();
        services.AddScoped<PersonalAdoption>();
    }

    internal static void MapPersonalPanel(this IEndpointRouteBuilder routes)
    {
        var panel = routes.MapGroup("/api/personal");
        panel.MapGet("/", ReadAsync).RequireScope(Scopes.ReadState);
        var writing = panel.MapGroup(string.Empty).RequireScope(Scopes.ManageClients);
        writing.AddEndpointFilter(CheckAsync);
        panel.MapGet("/{ownerId:guid}/traffic", TrafficPanel.ReadAsync).RequireScope(Scopes.ReadState)
            .AddEndpointFilter(CheckAsync);
        writing.MapPut("/{ownerId:guid}/traffic", TrafficPanel.SaveAsync).NotifyPeers("amnezia");
        writing.MapPost("/{ownerId:guid}/traffic/reset", TrafficPanel.ResetAsync).NotifyPeers("amnezia");
        writing.MapPost("/preview", PreviewAsync);
        writing.MapPost("/apply", ApplyAsync).AddEndpointFilter(ProfileAdmissionSync.RefreshAsync)
            .NotifyPeers("amnezia", "subscriptions");
        writing.MapAdoption();
        writing.MapProfileSettings();
        writing.MapProfileAccess();
        var devices = writing.MapGroup("/{ownerId:guid}/devices");
        devices.MapPost("/", PrepareAsync).NotifyPeers("amnezia", "subscriptions");
        devices.MapPut("/{deviceId:guid}", RenameDeviceAsync).NotifyPeers("amnezia", "subscriptions");
        devices.MapPut("/{deviceId:guid}/profiles/{profileId:guid}", RenameProfileAsync)
            .NotifyPeers("amnezia", "subscriptions");
        devices.MapPost("/{deviceId:guid}/invitation", InvitationAsync);
        devices.MapPost("/{deviceId:guid}/happ-invitation", HappInvitationAsync);
        writing.MapPost("/{ownerId:guid}/retry", RetryAsync).NotifyPeers("amnezia", "subscriptions");
    }

    private static async ValueTask<object?> CheckAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<PersonalPanelEditor>>();
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (PanelFault ex)
        {
            logger.LogDebug(ex, "Personal subscription change rejected");
            return ex.Result();
        }
        catch (ArgumentException ex)
        {
            logger.LogDebug(ex, "Invalid personal subscription settings");
            return PanelFault.Invalid().Result();
        }
        catch (DbUpdateConcurrencyException ex)
        {
            logger.LogWarning(ex, "Personal subscription changed during confirmation");
            return PanelFault.Stale().Result();
        }
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context,
        PersonalPanelReader reader,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var state = await reader.ListAsync(context.Request.Host.Host, ct).ConfigureAwait(false);
        return Results.Ok(state);
    }

    private static async Task<IResult> PreviewAsync(
        PanelDraft draft,
        PersonalPanelEditor editor,
        CancellationToken ct)
    {
        var preview = await editor.PreviewAsync(draft, ct).ConfigureAwait(false);
        return Results.Ok(preview);
    }

    private static async Task<IResult> ApplyAsync(
        PanelDraft draft,
        PersonalPanelEditor editor,
        CancellationToken ct)
    {
        await editor.ApplyAsync(draft, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> PrepareAsync(
        Guid ownerId,
        PanelName draft,
        PersonalDeviceEditor editor,
        CancellationToken ct)
    {
        var id = await editor.PrepareAsync(ownerId, draft, ct).ConfigureAwait(false);
        var created = new { id };
        return Results.Ok(created);
    }

    private static async Task<IResult> RenameDeviceAsync(
        Guid ownerId,
        Guid deviceId,
        PanelName draft,
        PersonalDeviceEditor editor,
        CancellationToken ct)
    {
        await editor.RenameAsync(ownerId, deviceId, null, draft, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> RenameProfileAsync(
        Guid ownerId,
        Guid deviceId,
        Guid profileId,
        PanelName draft,
        PersonalDeviceEditor editor,
        CancellationToken ct)
    {
        await editor.RenameAsync(ownerId, deviceId, profileId, draft, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> InvitationAsync(
        Guid ownerId,
        Guid deviceId,
        HttpContext context,
        AppDbContext db,
        PersonalSubscriptionLinks links,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var host = context.Request.Host.Host;
        var values = context.Request.Query["protocol"];
        var protocol = values.Count == 1 ? PersonalSelection.Parse(values[0]) : null;
        if (values.Count != 0 && protocol is null)
        {
            return Results.BadRequest();
        }

        var url = await db.AloneAsync(() => links.InvitationAsync(ownerId, deviceId, host, ct, protocol), ct)
            .ConfigureAwait(false);
        if (url is null)
        {
            throw PanelFault.Unavailable();
        }

        var invitation = new { url };
        return Results.Ok(invitation);
    }

    private static async Task<IResult> HappInvitationAsync(
        Guid ownerId,
        Guid deviceId,
        HttpContext context,
        AppDbContext db,
        PersonalSubscriptionLinks links,
        PersonalHappInvitations tickets,
        CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        var host = context.Request.Host.Host;
        var format = context.Request.Query["format"].ToString();
        var action = context.Request.Query["routing"].ToString();
        var url = await db.AloneAsync(() => links.HappInvitationAsync(ownerId, deviceId, host, tickets, format, action, ct), ct)
            .ConfigureAwait(false);
        if (url is null)
        {
            throw PanelFault.Unavailable();
        }

        return Results.Ok(new { url });
    }

    private static async Task<IResult> RetryAsync(
        Guid ownerId,
        PersonalAccessManager manager,
        CancellationToken ct)
    {
        var result = await manager.ReconcileAsync(ownerId, ct).ConfigureAwait(false);
        if (result.Outcome != AccessOutcome.Accepted)
        {
            throw PanelFault.From(result.Outcome);
        }

        return Results.NoContent();
    }
}
