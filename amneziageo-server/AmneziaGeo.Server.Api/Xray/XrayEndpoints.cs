using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Xray;

internal static class XrayEndpoints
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
        builder.Services.AddSingleton<IXrayRuntime>(services => services.GetRequiredService<XuiConnection>());
        builder.Services.AddSingleton<IXrayInventory>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayInbounds>(services => services.GetRequiredService<XuiAdapter>());
        builder.Services.AddSingleton<IXrayClients>(services => services.GetRequiredService<XuiAdapter>());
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

    private static async Task<IResult> SaveAsync(XuiSettingsRequest request, XuiConnection connection, CancellationToken ct)
    {
        var result = await connection.SaveAsync(request, ct).ConfigureAwait(false);
        return Results.Ok(result);
    }

    private static async Task<IResult> RemoveAsync(XuiConnection connection, CancellationToken ct)
    {
        await connection.RemoveAsync(ct).ConfigureAwait(false);
        return Results.NoContent();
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
            "xray-settings" => (500, "The server could not access its 3X-UI settings. Contact the server administrator."),
            _ => (502, "The server could not reach 3X-UI. Check whether the panel is running and accessible.")
        };
        var body = new Failure(code, message);
        return Results.Json(body, statusCode: status);
    }
}
