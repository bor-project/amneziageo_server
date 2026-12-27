using AmneziaGeo.Server.Api.Auth;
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
        var size = new RequestSizeLimitAttribute(8192);
        clients.MapGet("/{id:guid}/configurations", ConfigurationsAsync);
        clients.MapPost("/{id:guid}/configurations", CreateConfigurationAsync).WithMetadata(size);
        clients.MapPut("/configurations/{id:guid}/subscription", ChangeSubscriptionAsync).WithMetadata(size);
        clients.MapDelete("/configurations/{id:guid}", RemoveConfigurationAsync);
    }

    private static async Task<IResult> ConfigurationsAsync(
        Guid id,
        HttpContext context,
        XrayConfigurationService service,
        SubscriptionState state,
        PanelSettings panel,
        CertificateSelection certificates,
        CancellationToken ct)
    {
        var rows = await service.ListAsync(id, ct).ConfigureAwait(false);
        var request = context.Request;
        var answer = rows.Select(row =>
        {
            var address = SubscriptionAnswer.XrayAddress(state.Current, panel, request.IsHttps, request.Host.Host, row.SubscriptionId, certificates);
            return new { row.Id, row.Name, row.SubscriptionId, row.Ready, row.Links, Subscription = address };
        });
        return Results.Ok(answer);
    }

    private static async Task<IResult> CreateConfigurationAsync(
        Guid id,
        XrayConfigurationRequest request,
        XrayConfigurationService service,
        CancellationToken ct)
    {
        var ready = await service.CreateAsync(id, request, ct).ConfigureAwait(false);
        return Results.Ok(new { ready });
    }

    private static async Task<IResult> RemoveConfigurationAsync(Guid id, XrayConfigurationService service, CancellationToken ct)
    {
        await service.RemoveAsync(id, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeSubscriptionAsync(
        Guid id,
        XraySubscriptionRequest request,
        XrayConfigurationService service,
        CancellationToken ct)
    {
        await service.SetSubscriptionAsync(id, request, ct).ConfigureAwait(false);
        return Results.NoContent();
    }
}
