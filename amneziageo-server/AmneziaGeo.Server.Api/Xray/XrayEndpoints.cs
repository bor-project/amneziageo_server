using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Xray;

internal static partial class XrayEndpoints
{
    internal static void AddXray(this WebApplicationBuilder builder)
    {
        var database = builder.Configuration["Database:Path"] is { Length: > 0 } path
            ? path
            : ServerDatabase.DefaultPath();
        var fullPath = Path.GetFullPath(database);
        var directory = Path.GetDirectoryName(fullPath)!;
        builder.Services.AddSingleton(services =>
        {
            var protection = services.GetRequiredService<IDataProtectionProvider>();
            var logger = services.GetRequiredService<ILogger<XuiSettings>>();
            return new XuiSettings(directory, protection, logger);
        });
        builder.Services.AddHttpClient(XuiApi.ClientName, http =>
        {
            http.Timeout = TimeSpan.FromSeconds(8);
            http.MaxResponseContentBufferSize = 64 * 1024 * 1024;
        })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(4),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            })
            .RemoveAllLoggers();

        builder.Services.AddSingleton<XuiConnection>();
        builder.Services.AddSingleton<XuiAdapter>();
        builder.Services.AddSingleton<XrayInterfaceGate>();
        builder.Services.AddSingleton<IXrayRouting, XuiRouting>();
        builder.Services.AddSingleton<XrayRouteSignal>();
        builder.Services.AddScoped<XrayRouteService>();
        builder.Services.AddHostedService<XrayRouteWatch>();
        builder.Services.AddScoped<XrayInterfaceService>();
        builder.Services.AddScoped<XrayConfigurationService>();
        builder.Services.AddScoped<IXraySubscriptionSource>(services => services.GetRequiredService<XrayConfigurationService>());
        builder.Services.AddSingleton<IXrayInterfaceReader>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayInterfaceWriter>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayRuntime>(services => services.GetRequiredService<XuiConnection>());
        builder.Services.AddSingleton<IXrayInventory>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayInbounds>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayClients>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayClientPolicyWriter>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXraySubscriptionPolicy>(services => services.GetRequiredService<XuiAdapter>());
    }

    internal static void MapXray(this IEndpointRouteBuilder routes)
    {
        var settings = routes.MapGroup("/api/xray/3x-ui").RequireScope(Scopes.ManageAccess);
        settings.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context).ConfigureAwait(false);
            }
            catch (XrayFailure ex)
            {
                return Problem(ex.Code);
            }
        });
        settings.MapGet("/", ReadAsync);
        settings.MapGet("/status", StatusAsync);
        var size = new RequestSizeLimitAttribute(8192);
        settings.MapPut("/", SaveAsync).WithMetadata(size);
        settings.MapDelete("/", RemoveAsync);
        MapXrayInterfaces(routes);
        MapXrayClients(routes);
        MapXrayRouting(routes);
    }

    private static async Task<IResult> ReadAsync(XuiConnection connection, CancellationToken ct)
    {
        var result = await connection.ReadSettingsAsync(ct).ConfigureAwait(false);
        return Results.Ok(result);
    }

    private static async Task<IResult> StatusAsync(IXrayRuntime runtime, CancellationToken ct)
    {
        var result = await runtime.ReadStatusAsync(ct).ConfigureAwait(false);
        return Results.Ok(result);
    }

    private static async Task<IResult> SaveAsync(
        XuiSettingsRequest request,
        XuiConnection connection,
        XrayInterfaceGate gate,
        CancellationToken ct)
    {
        await gate.Writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await connection.SaveAsync(request, ct).ConfigureAwait(false);
            return Results.Ok(result);
        }
        finally
        {
            gate.Writes.Release();
        }
    }

    private static async Task<IResult> RemoveAsync(
        XuiConnection connection,
        XrayInterfaceGate gate,
        CancellationToken ct)
    {
        await gate.Writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await connection.RemoveAsync(ct).ConfigureAwait(false);
            return Results.NoContent();
        }
        finally
        {
            gate.Writes.Release();
        }
    }

    private static IResult Problem(string code)
    {
        var (status, message) = code switch
        {
            "xray-address" => (400, "Enter the HTTPS address of the 3X-UI panel."),
            "xray-token-required" => (400, "Enter a valid 3X-UI API token."),
            "xray-not-configured" => (409, "Save the 3X-UI connection first."),
            "xray-token-unreadable" => (409, "The saved token could not be read. Enter a new 3X-UI API token."),
            "xray-panel-changed" => (409, "A different 3X-UI panel answered. Check the address and enter its API token."),
            "xray-unauthorized" => (422, "3X-UI rejected the API token. Check it in 3X-UI."),
            "xray-forbidden" => (422, "The token cannot read the 3X-UI status. Check its permissions."),
            "xray-route" or "xray-redirect" or "xray-response" => (422, "The 3X-UI API did not answer at this address. Check the full HTTPS panel address."),
            "xray-tls" => (422, "The server could not verify the 3X-UI certificate. Check its name and certificate chain."),
            "xray-timeout" => (504, "3X-UI did not respond in time. Check that the panel is available and retry."),
            "xray-client-missing" => (404, "The Xray client was not found. Reload the client list."),
            "xray-inbound-missing" or "xray-no-pending" => (404, "The Xray inbound or its pending operation was not found."),
            "xray-read-only" or "xray-version" => (409, "This operation is unavailable for the current 3X-UI connection."),
            "xray-revision" or "xray-identity-conflict" => (409, "The inbound changed. Reload it and review the operation again."),
            "xray-operation-pending" => (409, "Check the outcome of the pending operation first."),
            "xray-operation-unreadable" => (409, "The pending operation could not be opened. Contact the server administrator."),
            "xray-port-conflict" => (409, "Another inbound uses this listen address and TCP port."),
            "xray-fallbacks" => (409, "A fallback uses this inbound. Change the fallback in 3X-UI first."),
            "xray-in-use" => (409, "Disable the inbound and remove its dependencies before deleting it."),
            "xray-auto-tag" => (409, "Set a stable inbound tag in 3X-UI before changing its port."),
            "xray-fields" or "xray-listen" or "xray-port" or "xray-path" or "xray-mode" or "xray-target"
                or "xray-server-names" or "xray-short-ids" or "xray-private-key" or "xray-host"
                or "xray-inbound-request" => (400, "Check the Xray inbound fields."),
            "xray-client-request" => (400, "Check the Xray client fields."),
            "xray-client-policy" => (400, "Check the access expiry, traffic limit, IP limit and group."),
            "xray-routing-loopback" => (400, "Enter a loopback address for a core in the shared network namespace."),
            "xray-routing-admin" => (403, "Use a 3X-UI admin API token to read and apply inbound routing."),
            "xray-routing-enabled" => (409, "Disable AmneziaGeo routing in Routing → Xray before changing this connection."),
            "xray-routing-revision" => (409, "The routing preview changed. Refresh it and review the current changes."),
            "xray-routing-incompatible" => (409, "The Xray routing preview has conflicting settings. Review those settings before applying."),
            "xray-routing-target" => (400, "Enter a host or IP address, a valid port and a transport protocol."),
            "xray-routing-core" => (409, "Start Xray in 3X-UI, then apply routing again."),
            "xray-routing-unconfirmed" => (422, "3X-UI did not confirm the routing change. Review its Xray status and refresh the preview."),
            "xray-routing-recovery" => (502, "The last routing configuration could not be verified. Check the Xray template in 3X-UI."),
            "xray-rejected" => (422, "3X-UI rejected the inbound change. Check the settings in 3X-UI."),
            "xray-settings" => (500, "The server could not access its 3X-UI settings. Contact the server administrator."),
            _ => (502, "The server could not reach 3X-UI. Check whether the panel is running and accessible.")
        };
        var body = new Failure(code, message);
        return Results.Json(body, statusCode: status);
    }
}
