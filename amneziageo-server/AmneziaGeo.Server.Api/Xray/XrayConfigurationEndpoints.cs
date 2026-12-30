using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Xray;

internal static partial class XrayEndpoints
{
    private static void MapXrayConfigurations(IEndpointRouteBuilder group)
    {
        var clients = group.MapGroup("").RequireScope(Scopes.ManageClients);
        clients.AddEndpointFilter(PublishSubscriptionChangeAsync);
        var size = new RequestSizeLimitAttribute(8192);
        clients.MapGet("/{id:guid}/configurations", ConfigurationsAsync);
        clients.MapPost("/{id:guid}/configurations", CreateConfigurationAsync).WithMetadata(size);
        clients.MapPut("/configurations/{id:guid}/name", RenameConfigurationAsync).WithMetadata(size);
        clients.MapPut("/configurations/{id:guid}/subscription", ChangeSubscriptionAsync).WithMetadata(size);
        clients.MapDelete("/configurations/{id:guid}", RemoveConfigurationAsync);
    }

    private static async Task<IResult> RenameConfigurationAsync(
        Guid id,
        XrayConfigurationName draft,
        XrayConfigurationService service,
        CancellationToken ct)
    {
        var failure = await service.RenameAsync(id, draft, ct).ConfigureAwait(false);
        return failure is null ? Results.NoContent() : failure.Result();
    }

    private static async Task<IResult> ConfigurationsAsync(
        Guid id,
        HttpContext context,
        XrayConfigurationService service,
        SubscriptionState state,
        PanelSettings panel,
        CertificateSelection certificates,
        SubscriptionViewReader views,
        CancellationToken ct)
    {
        var rows = await service.ListAsync(id, ct).ConfigureAwait(false);
        var exported = await XrayHelloLinks.ExportAsync(rows, context, ct).ConfigureAwait(false);
        var request = context.Request;
        var ids = exported.Select(row => row.SubscriptionId);
        var available = await views.ForXrayAsync(ids, request, ct).ConfigureAwait(false);
        var answer = exported.Select(row =>
        {
            var address = SubscriptionAnswer.XrayAddress(state.Current, panel, request.IsHttps, request.Host.Host, row.SubscriptionId, certificates);
            var formats = available.GetValueOrDefault(row.SubscriptionId, SubscriptionViews.Empty);
            return new { row.Id, row.ClientId, row.Name, row.SubscriptionId, row.Ready, row.Links, Subscription = address, SubscriptionViews = formats };
        });
        return Results.Ok(answer);
    }

    private static async Task<IResult> CreateConfigurationAsync(
        Guid id,
        XrayConfigurationRequest request,
        XrayConfigurationService service,
        XrayRouteSignal routing,
        CancellationToken ct)
    {
        var ready = await service.CreateAsync(id, request, ct).ConfigureAwait(false);
        routing.Changed();
        return Results.Ok(new { ready });
    }

    private static async Task<IResult> RemoveConfigurationAsync(
        Guid id,
        XrayConfigurationService service,
        XrayRouteSignal routing,
        CancellationToken ct)
    {
        await service.RemoveAsync(id, ct).ConfigureAwait(false);
        routing.Changed();
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeSubscriptionAsync(
        Guid id,
        XraySubscriptionRequest request,
        XrayConfigurationService service,
        CancellationToken ct)
    {
        await service.SetSubscriptionAsync(id, request, isClientId: false, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static void MapXrayClients(IEndpointRouteBuilder routes)
    {
        var clients = routes.MapGroup("/api/clients/xray").RequireScope(Scopes.ManageClients);
        clients.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (XrayFailure ex)
            {
                if (ex.Code == "xray-revision" && context.HttpContext.Request.Headers.ContainsKey("If-Match"))
                {
                    var error = new Failure(ex.Code, "The client policy changed. Review the current settings and try again.");
                    return Results.Json(error, statusCode: StatusCodes.Status412PreconditionFailed);
                }
                return Problem(ex.Code);
            }
        });
        var size = new RequestSizeLimitAttribute(8192);
        clients.AddEndpointFilter(PublishSubscriptionChangeAsync);
        clients.MapGet("/", ListXrayClientsAsync);
        clients.MapGet("/{id:guid}", ReadXrayClientAsync);
        clients.MapGet("/candidate/{id:guid}", ImportCandidatesAsync);
        clients.MapPost("/import", ImportXrayClientAsync).WithMetadata(size);
        clients.MapPut("/{id:guid}/policy", SetXrayClientPolicyAsync).WithMetadata(size);
        clients.MapPut("/{id:guid}/subscription", SetXrayClientSubscriptionAsync).WithMetadata(size);
    }

    private static async ValueTask<object?> PublishSubscriptionChangeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var result = await next(context).ConfigureAwait(false);
        var http = context.HttpContext;
        if (!HttpMethods.IsGet(http.Request.Method)
            && result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
        {
            http.RequestServices.GetRequiredService<SubscriptionChanges>().Published();
            http.RequestServices.GetService<FederationChanges>()?.Publish("amnezia", "subscriptions");
        }

        return result;
    }

    private static async Task<IResult> ListXrayClientsAsync(XrayConfigurationService service, CancellationToken ct)
    {
        var rows = await service.ListClientsAsync(ct).ConfigureAwait(false);
        return Results.Ok(rows);
    }

    private static async Task<IResult> ReadXrayClientAsync(
        Guid id,
        HttpContext context,
        XrayConfigurationService service,
        SubscriptionState state,
        PanelSettings panel,
        CertificateSelection certificates,
        SubscriptionViewReader views,
        CancellationToken ct)
    {
        var row = await service.ReadClientAsync(id, ct).ConfigureAwait(false);
        var exported = await XrayHelloLinks.ExportAsync(row.Configurations, context, ct).ConfigureAwait(false);
        var request = context.Request;
        var host = request.Host.Host;
        var subscription = SubscriptionAnswer.XrayAddress(state.Current, panel, request.IsHttps, host, row.SubscriptionId, certificates);
        var mixed = SubscriptionAnswer.XrayAddress(state.Current, panel, request.IsHttps, host, row.SubscriptionId, certificates, mixed: true);
        var ids = new[] { row.SubscriptionId };
        var available = await views.ForXrayAsync(ids, request, ct).ConfigureAwait(false);
        var formats = available.GetValueOrDefault(row.SubscriptionId, SubscriptionViews.Empty);
        var revision = row.Policy is null ? null : XrayClientState.Revision(row.Policy);
        return Results.Ok(new
        {
            row.Id, row.Name, row.SubscriptionId, row.Status, row.Problem, row.Policy, row.Traffic, row.AvailableHosts, Configurations = exported,
            Subscription = subscription, MixedSubscription = mixed, SubscriptionViews = formats, PolicyRevision = revision
        });
    }

    private static async Task<IResult> ImportCandidatesAsync(Guid id, XrayConfigurationService service, CancellationToken ct)
    {
        var candidates = await service.ImportCandidatesAsync(id, ct).ConfigureAwait(false);
        return Results.Ok(candidates);
    }

    private static async Task<IResult> ImportXrayClientAsync(
        XrayImportRequest request,
        XrayConfigurationService service,
        XrayRouteSignal routing,
        CancellationToken ct)
    {
        var id = await service.ImportAsync(request, ct).ConfigureAwait(false);
        routing.Changed();
        return Results.Ok(new { id });
    }

    private static async Task<IResult> SetXrayClientPolicyAsync(
        Guid id,
        XrayClientPolicy policy,
        HttpContext context,
        XrayConfigurationService service,
        CancellationToken ct)
    {
        var revision = PolicyRevision(context.Request);
        await service.SetPolicyAsync(id, policy, revision, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    internal static string? PolicyRevision(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("If-Match", out var tags) || tags == "*")
        {
            return null;
        }
        if (tags.Count != 1 || tags[0] is not { Length: 66 } tag || tag[0] != '"' || tag[^1] != '"'
            || !tag[1..^1].All(char.IsAsciiHexDigitLower))
        {
            throw new XrayFailure("xray-revision");
        }
        return tag[1..^1];
    }

    private static async Task<IResult> SetXrayClientSubscriptionAsync(
        Guid id,
        XraySubscriptionRequest request,
        XrayConfigurationService service,
        CancellationToken ct)
    {
        await service.SetSubscriptionAsync(id, request, isClientId: true, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}
