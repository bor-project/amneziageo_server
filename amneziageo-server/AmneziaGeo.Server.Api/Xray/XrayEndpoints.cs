using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Api.Traffic;

namespace AmneziaGeo.Server.Api.Xray;

internal static partial class XrayEndpoints
{
    internal static void AddXray(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<XrayInterfaceGate>();
        builder.Services.AddSingleton<IXrayCoreProcess, NativeXrayCore>();
        builder.Services.AddSingleton<NativeXrayStore>();
        builder.Services.AddSingleton<NativeXrayRuntime>();
        builder.Services.AddSingleton<IXrayTrafficLimits>(services => services.GetRequiredService<NativeXrayRuntime>());
        builder.Services.AddSingleton<IXrayActivity>(services => services.GetRequiredService<NativeXrayRuntime>());
        builder.Services.AddHostedService(services => services.GetRequiredService<NativeXrayRuntime>());
        builder.Services.AddSingleton<NativeXrayInbounds>();
        builder.Services.AddSingleton<NativeXrayClients>();
        builder.Services.AddSingleton<IXrayInterfaceReader>(services => services.GetRequiredService<NativeXrayInbounds>());
        builder.Services.AddSingleton<IXrayInterfaceWriter>(services => services.GetRequiredService<NativeXrayInbounds>());
        builder.Services.AddSingleton<IXrayInventory>(services => services.GetRequiredService<NativeXrayInbounds>());
        builder.Services.AddSingleton<IXrayClients>(services => services.GetRequiredService<NativeXrayClients>());
        builder.Services.AddSingleton<IXrayClientPolicyWriter>(services => services.GetRequiredService<NativeXrayClients>());
        builder.Services.AddSingleton<IXraySubscriptionPolicy>(services => services.GetRequiredService<NativeXrayClients>());
        builder.Services.AddSingleton<IXrayRouting, NativeXrayRouting>();
        builder.Services.AddSingleton<XrayRouteSignal>();
        builder.Services.AddSingleton<XrayDnsAdapter>();
        if (builder.Services.Any(service => service.ServiceType == typeof(StandInBook)))
        {
            builder.Services.AddSingleton<XrayStandIns>();
        }
        builder.Services.AddScoped<XrayRouteService>();
        builder.Services.AddScoped<IRouteWriteGuard>(services => services.GetRequiredService<XrayRouteService>());
        builder.Services.AddHostedService<XrayRouteWatch>();
        builder.Services.AddScoped<XrayInterfaceService>();
        builder.Services.AddScoped<XrayConfigurationService>();
        builder.Services.AddScoped<IXraySubscriptionCatalog, NativeXraySubscriptionCatalog>();
        builder.Services.AddScoped<XrayHelloOffer>();
        builder.Services.AddSingleton<XrayAdmissionTickets>();
        builder.Services.AddSingleton<IXrayOutbound, XrayOutboundRuntime>();
        builder.Services.AddScoped<XrayHelloFeatures>();
        builder.Services.AddScoped<FederationXrayHelloSources>();
        builder.Services.AddScoped<IXraySubscriptionSource>(services => services.GetRequiredService<XrayConfigurationService>());
    }

    internal static void MapXray(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/xray/status", StatusAsync).RequireCaller();
        MapXrayInterfaces(routes);
        MapXrayClients(routes);
        MapXrayRouting(routes);
    }

    private static async Task<IResult> StatusAsync(
        HttpContext context,
        IXrayCoreProcess core,
        IXrayActivity activity,
        CancellationToken ct)
    {
        var caller = context.Caller();
        if (caller is null || (!caller.Holds(Scopes.ReadState) && !caller.Holds(Scopes.ManageAccess)))
        {
            var failure = new Failure("forbidden", "the account cannot read the Xray status");
            return Results.Json(failure, statusCode: StatusCodes.Status403Forbidden);
        }

        var coreVersion = await core.VersionAsync(ct).ConfigureAwait(false);
        var status = await activity.ReadActivityAsync(ct).ConfigureAwait(false);
        return Results.Ok(new { coreVersion, status.CoreState, status.RunningInbounds });
    }

    private static IResult Problem(string code)
    {
        var (status, message) = code switch
        {
            "xray-core-missing" => (503, "Xray-core is missing. Ask the administrator to install the server package with Xray-core."),
            "xray-core-failed" => (422, "Xray could not apply the configuration. Check the listen address, port and transport settings."),
            "xray-advanced" or "xray-variants" => (400, "Check the advanced settings and publication addresses."),
            "xray-protocol" => (400, "Choose VLESS, VMess or Trojan with REALITY over TCP or XHTTP. Vision requires VLESS over TCP."),
            "xray-panel-changed" or "xray-not-configured" => (409, "This configuration belongs to another Xray instance. Check the local interfaces."),
            "xray-read-only" or "xray-version" => (409, "This operation is unavailable for this Xray interface."),
            "xray-fallbacks" => (409, "Remove the fallback using this inbound first."),
            "xray-auto-tag" => (409, "Set a stable inbound tag before changing its port."),
            "resolver-unavailable" => (503, "Check the DNS service and retry."),
            "xray-routing-core" => (409, "Check that the Xray interface is enabled and running."),
            "xray-routing-unconfirmed" => (422, "Xray could not confirm the routing change. Review the rules and refresh the preview."),
            "xray-routing-recovery" => (502, "The previous Xray configuration could not be restored. Contact the server administrator."),
            "xray-settings" => (500, "Xray settings are unavailable. Ask the administrator to check the database and its protection keys."),
            "xray-rejected" => (422, "Xray rejected this change. Check the settings and try again."),
            "xray-client-missing" => (404, "The Xray client was not found. Reload the client list."),
            "xray-inbound-missing" or "xray-no-pending" => (404, "The Xray inbound or its pending operation was not found."),
            "xray-revision" or "xray-identity-conflict" => (409, "The inbound changed. Reload it and review the operation again."),
            "xray-operation-pending" => (409, "Check the outcome of the pending operation first."),
            "xray-operation-unreadable" => (409, "The pending operation could not be opened. Contact the server administrator."),
            "xray-port-conflict" => (409, "Another inbound uses this listen address and TCP port."),
            "xray-in-use" => (409, "Disable the inbound and remove its dependencies before deleting it."),
            "xray-fields" or "xray-listen" or "xray-port" or "xray-path" or "xray-mode" or "xray-target"
                or "xray-server-names" or "xray-short-ids" or "xray-private-key" or "xray-host"
                or "xray-inbound-request" => (400, "Check the Xray inbound fields."),
            "xray-client-request" => (400, "Check the Xray client fields."),
            "xray-client-policy" => (400, "Check the access expiry, traffic limit, IP limit and group."),
            "xray-routing-revision" => (409, "The routing preview changed. Refresh it and review the current changes."),
            "xray-routing-incompatible" => (409, "The Xray routing preview has conflicting settings. Review those settings before applying."),
            "xray-routing-target" => (400, "Enter a host or IP address, a valid port and a transport protocol."),
            _ => (502, "Xray is unavailable. Check the core status and try again.")
        };
        var body = new Failure(code, message);
        return Results.Json(body, statusCode: status);
    }
}
