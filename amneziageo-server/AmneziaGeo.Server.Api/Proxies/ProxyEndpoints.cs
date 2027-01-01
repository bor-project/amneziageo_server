using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Status;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using AmneziaGeo.Server.Api.Firewall;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Routing.Firewall;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Proxies;

/// <summary>
/// Maps transport proxy management routes.
/// </summary>
public static class ProxyEndpoints
{
    /// <summary>
    /// Registers the proxy routes.
    /// </summary>
    public static IEndpointRouteBuilder MapTransportProxies(this IEndpointRouteBuilder routes)
    {
        var reading = routes.MapGroup("/api/proxies").RequireScope(Scopes.ReadState);
        reading.MapGet("/udp", (HttpContext context) => Results.Ok(context.RequestServices.GetService<SharedUdpHost>()?.Snapshot() ?? []));
        reading.MapGet("/udp-grants", async (HttpContext http, CancellationToken ct) =>
        {
            var targets = http.RequestServices.GetService<FederationUdpTargets>();
            var packageProxies = targets is null || targets.ProxyKind != "package"
                ? Array.Empty<UdpProxyChoice>() : await targets.PackageChoicesAsync(ct).ConfigureAwait(false);
            return Results.Ok(new { packageProxies });
        });
        reading.MapGet("/", async (TransportProxyStore store, PanelStore panels, ServiceServer runtime, HttpContext context, CancellationToken ct) =>
        {
            var naming = (await panels.ReadAsync(ct).ConfigureAwait(false)).ProxyNameTemplate;
            var proxies = await store.ListAsync(ct).ConfigureAwait(false);
            var ids = proxies.Select(proxy => proxy.Id).ToArray();
            var grants = await store.ListUdpTargetGrantsAsync(ids, ct).ConfigureAwait(false);
            var effective = grants.Count == 0 ? null : await store.TargetsAsync(proxies, ct).ConfigureAwait(false);
            var sources = grants.ToLookup(grant => grant.ProxyId);
            return Results.Ok(proxies.Select(proxy => ProxyResponse.Of(proxy) with
            {
                DisplayName = ProxyText.Title(proxy, naming, context.Request.Host.Host.Trim('[', ']')),
                UdpTargetGrants = [.. sources[proxy.Id].Select(grant =>
                    UdpTargetSource.Of(grant, effective?[proxy.Id], proxy.AllowAnonymous))],
                Fault = runtime.Faults.GetValueOrDefault(-proxy.Id) is { } fault && fault != "proxy-service-disabled" ? fault : string.Empty,
            }));
        });
        var writing = routes.MapGroup("/api/proxies").RequireScope(Scopes.ManageProxies).NotifyPeers("proxy");
        writing.AddEndpointFilter<UdpChangesFilter>();
        writing.MapGet("/draft", (PanelSettings panel) => Results.Ok(ProxyResponse.Of(new TransportProxyEntity
        {
            Name = "proxy", Port = panel.Port, Path = ConfigDefaults.WebSocketPath(), UseCertificate = true,
            TargetsJson = ProxyTargetRules.Write(ProxyTargetRules.LocalOnly),
        })));
        writing.MapPost("/", (ProxyRequest draft, HttpContext context, CancellationToken ct) => SaveAsync(0, draft, context, ct)).Recheck(ServiceChanges.Proxy);
        writing.MapPut("/{id:long}", SaveAsync).Recheck(ServiceChanges.Proxy);
        writing.MapPost("/{id:long}/move", async (long id, MoveProxyRequest request, TransportProxyStore store, CancellationToken ct) =>
            await store.MoveAsync(id, request.Up, ct, request.TargetId).ConfigureAwait(false) ? Results.NoContent() : Results.NotFound());
        writing.MapDelete("/{id:long}", RemoveAsync).Recheck(ServiceChanges.Proxy);
        writing.MapGet("/{id:long}/tokens", async (long id, TransportProxyStore store, CancellationToken ct) =>
            await store.FindAsync(id, ct).ConfigureAwait(false) is { } proxy ? Results.Ok(store.Tokens(proxy)) : Results.NotFound());
        writing.MapPost("/{id:long}/tokens", async (long id, ProxyTokenRequest request, TransportProxyStore store, HttpContext context, CancellationToken ct) =>
        {
            var result = await store.MintAsync(id, request.Name ?? string.Empty, ct).ConfigureAwait(false);
            if (result.Minted is null)
            {
                return Refuse(result.Error, result.Error, result.Error == "unknown-proxy" ? 404 : result.Error == "bad-proxy-token-name" ? 400 : 409);
            }

            await SettleAsync(context.RequestServices, ct).ConfigureAwait(false);
            DoNotCache(context);
            return Results.Ok(result.Minted);
        });
        writing.MapDelete("/{id:long}/tokens/{tokenId:guid}", async (long id, Guid tokenId, TransportProxyStore store, HttpContext context, CancellationToken ct) =>
        {
            if (!await store.RevokeAsync(id, tokenId.ToString("D"), ct).ConfigureAwait(false))
            {
                return Results.NotFound();
            }

            await SettleAsync(context.RequestServices, ct).ConfigureAwait(false);
            return Results.NoContent();
        });
        writing.MapGet("/{id:long}/export", async (long id, TransportProxyStore store, HttpContext context, CancellationToken ct) =>
        {
            var proxy = await store.FindAsync(id, ct).ConfigureAwait(false);
            if (proxy is null)
            {
                return Results.NotFound();
            }

            if (proxy.IsHttp && !proxy.IsHttpV2)
            {
                return Refuse("proxy-protocol", "convert the legacy proxy before exporting it", 409);
            }

            var panel = context.RequestServices.GetRequiredService<PanelSettings>();
            var options = context.RequestServices.GetRequiredService<WebOptions>();
            if (ProxySecurity.Check(proxy, Listening.Chain(options, panel), Listening.Key(options, panel),
                selection: context.RequestServices.GetService<CertificateSelection>()) is { } fault)
            {
                return Refuse(fault.Code, fault.Message, 409);
            }

            var transport = proxy.IsHttpV2 ? "http" : proxy.Transport;
            var credentials = await store.CredentialsAsync(proxy, ct).ConfigureAwait(false);
            var targets = await store.TargetsAsync(proxy, ct).ConfigureAwait(false);
            var certificate = proxy.Certificate.Length > 0 ? proxy.Certificate : Listening.Chain(options, panel);
            var certificateKey = proxy.CertificateKey.Length > 0 ? proxy.CertificateKey
                : proxy.Certificate.Length > 0 ? proxy.Certificate : Listening.Key(options, panel);
            var bearerIds = store.BearerIds(proxy);
            var entry = new ProxyServiceEntry(proxy.Id, proxy.Name, transport, proxy.Host, proxy.Port, proxy.Path,
                credentials, proxy.UsesCertificate, proxy.HttpMethod, proxy.ProtocolVersion, proxy.ListenPort,
                certificate, certificateKey, false, targets, proxy.ServerName, proxy.Pin, proxy.AllowAnonymous, bearerIds);
            var catalog = ProxyCatalog.ForExport([entry]);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(catalog, ProxyCatalog.Json);
        });
        return routes;
    }

    private static async Task<IResult> SaveAsync(long id, ProxyRequest request, HttpContext context, CancellationToken ct)
    {
        var services = context.RequestServices;
        var store = services.GetRequiredService<TransportProxyStore>();
        var requestId = request.CreateRequestId;
        var tokenName = request.InitialTokenName?.Trim();
        if (tokenName is { Length: 0 })
        {
            tokenName = null;
        }

        if (id != 0 && (requestId.HasValue || tokenName is not null)
            || requestId == Guid.Empty || tokenName is not null && !requestId.HasValue)
        {
            return Refuse("bad-proxy-create-request", "the request identifier is required for initial token creation");
        }

        if (requestId is { } key)
        {
            DoNotCache(context);
            var prior = await store.FindCreatedAsync(key, ct).ConfigureAwait(false);
            if (prior is not null)
            {
                return CreationResult(prior, null);
            }
        }

        var held = id == 0 ? null : await store.FindAsync(id, ct).ConfigureAwait(false);
        if (id != 0 && held is null)
        {
            return Refuse("unknown-proxy", "the proxy does not exist", 404);
        }

        var draft = request.Draft(held);
        if (tokenName is not null && (!draft.Hosted || !TransportProxyStore.ValidTokenName(tokenName)))
        {
            return Refuse("bad-proxy-token-name", "the initial token needs a name of 1 to 64 characters and a hosted proxy");
        }

        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ProxyEndpoints));
        var fault = ProxyRules.Check(draft);
        if (fault is not null)
        {
            return Refuse(fault.Error, fault.Message);
        }

        var panel = services.GetRequiredService<PanelSettings>();
        var options = services.GetRequiredService<WebOptions>();
        if (ProxySecurity.Check(draft, Listening.Chain(options, panel), Listening.Key(options, panel), logger,
                selection: services.GetService<CertificateSelection>()) is { } certificate)
        {
            return Refuse(certificate.Code, certificate.Message);
        }

        if (await services.GetRequiredService<ProxyRules>().QuicConflictAsync(draft, id, ct, Listening.Chain(options, panel), Listening.Key(options, panel)).ConfigureAwait(false) is { } udp)
        {
            return Refuse("quic-port-requires-one-certificate", udp, 409);
        }

        var all = await store.ListAsync(ct).ConfigureAwait(false);
        if (all.Any(proxy => proxy.Id != id && (proxy.Transport == draft.Transport || proxy.IsHttp && draft.IsHttp)
            && string.Equals(proxy.Name, draft.Name.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return Refuse("name-taken", "a proxy already uses that name and transport", 409);
        }

        if (await services.GetRequiredService<ProxyRules>().ConflictAsync(draft.ListenPort == 0 ? draft.Port : draft.ListenPort, draft.Path, id, held?.LegacyConfigId, ct).ConfigureAwait(false) is { } conflict)
        {
            return Results.Json(new { error = "proxy-path-taken", message = "the path is used by " + conflict, entity = conflict, field = "path" }, statusCode: 409);
        }

        if (await services.GetRequiredService<ServiceServer>().CheckUdpAsync(ct, proxy: draft, proxyId: id).ConfigureAwait(false) is { } listener)
        {
            return Results.Json(new { error = listener.Error, message = listener.Message, field = "listenPort" }, statusCode: 409);
        }

        var previous = request.Keep == true ? await services.GetRequiredService<FirewallApplier>().PlanAsync(ct).ConfigureAwait(false) : null;
        var db = services.GetRequiredService<AppDbContext>();
        var legacy = held?.LegacyConfigId is { } configId
            ? await db.Configs.AsNoTracking().SingleOrDefaultAsync(one => one.Id == configId, ct).ConfigureAwait(false) : null;
        var save = await SaveProxyAsync(store, id, draft, requestId, tokenName, logger, ct).ConfigureAwait(false);
        if (save.Proxy is not { } saved)
        {
            return Results.Conflict(new { error = save.Error, message = "the UDP destinations conflict with invited destinations", field = "targets" });
        }

        if (save.Repeated)
        {
            return CreationResult(saved, null);
        }

        var failure = string.Empty;
        try
        {
            await SettleAsync(services, ct, previous).ConfigureAwait(false);
            await ApplyConnectionsAsync(services, saved.Id, ct).ConfigureAwait(false);
            if (saved.IsEnabled && saved.Hosted && services.GetRequiredService<FrontOptions>().Enabled)
            {
                failure = services.GetRequiredService<ServiceServer>().Faults.GetValueOrDefault(-saved.Id) ?? string.Empty;
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogWarning(ex, "The proxy listener could not be applied");
            failure = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? "udp-port-held-by-another-process" : "proxy-listener-unavailable";
        }

        if (failure.Length > 0)
        {
            await store.RestoreAsync(saved.Id, held, legacy?.WebSocket, legacy?.UpdatedUtc, CancellationToken.None).ConfigureAwait(false);
            try
            {
                await SettleAsync(services, CancellationToken.None).ConfigureAwait(false);
                await ApplyConnectionsAsync(services, saved.Id, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The previous proxy listeners could not be restored");
                return Refuse("proxy-restore-failed", "the previous settings were restored but their listeners require attention", 503);
            }

            ct.ThrowIfCancellationRequested();
            return Results.Json(new { error = "proxy-listener-unavailable", field = "listenPort", reason = failure,
                message = "the proxy listener could not start; the previous settings were restored" }, statusCode: 409);
        }

        return requestId.HasValue ? CreationResult(saved, save.InitialToken) : Results.Ok(ProxyResponse.Of(saved));
    }

    private static IResult CreationResult(TransportProxyEntity proxy, MintedProxyToken? initialToken)
    {
        var settings = ProxyResponse.Of(proxy);
        var response = new ProxyCreationResponse(settings, initialToken);
        return Results.Ok(response);
    }

    private static void DoNotCache(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
    }

    private static async Task<IResult> RemoveAsync(long id, HttpContext context, CancellationToken ct)
    {
        var store = context.RequestServices.GetRequiredService<TransportProxyStore>();
        if (await store.FindAsync(id, ct).ConfigureAwait(false) is null)
        {
            return Refuse("unknown-proxy", "the proxy does not exist", 404);
        }

        if (!await store.RemoveUnusedAsync(id, ct).ConfigureAwait(false))
        {
            return Refuse("proxy-in-use-by-outbound", "a linked server connection uses the proxy", 409);
        }

        await SettleAsync(context.RequestServices, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task ApplyConnectionsAsync(IServiceProvider services, long proxyId, CancellationToken ct)
    {
        var db = services.GetRequiredService<AppDbContext>();
        if (!await db.Outbounds.AnyAsync(one => one.ProxyId == proxyId, ct).ConfigureAwait(false))
        {
            return;
        }

        var host = services.GetRequiredService<OutboundHost>();
        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var outbounds = await services.GetRequiredService<OutboundStore>().ListAsync(ct).ConfigureAwait(false);
        foreach (var outbound in outbounds.Where(one => one.ProxyId == proxyId))
        {
            await host.ApplyAsync(outbound, ct).ConfigureAwait(false);
        }

        await services.GetRequiredService<RouteApplier>().SettleAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(TransportProxyEntity? Proxy, MintedProxyToken? InitialToken, bool Repeated, string? Error)> SaveProxyAsync(
        TransportProxyStore store,
        long id,
        TransportProxyEntity draft,
        Guid? requestId,
        string? tokenName,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            if (requestId is { } key)
            {
                var created = await store.CreateAsync(draft, key, tokenName, ct).ConfigureAwait(false);
                return (created.Proxy, created.InitialToken, created.Repeated, null);
            }

            var saved = await store.SaveAsync(id, draft, ct).ConfigureAwait(false);
            return (saved, null, false, null);
        }
        catch (ProxyUdpTargetPolicyException ex)
        {
            logger.LogWarning(ex, "The UDP destinations of proxy {ProxyId} were not changed", id);
            return (null, null, false, ex.Code);
        }
    }

    private static async Task SettleAsync(IServiceProvider services, CancellationToken ct, FirewallPlan? previous = null)
    {
        var subscriptions = services.GetRequiredService<SubscriptionServer>();
        await subscriptions.ReleaseSharedAsync(ct).ConfigureAwait(false);
        var updates = services.GetRequiredService<ClientUpdateServer>();
        await updates.ReleaseSharedAsync(ct).ConfigureAwait(false);
        await services.GetRequiredService<ServiceServer>().SettleAsync(ct).ConfigureAwait(false);
        await subscriptions.ApplyAsync(services.GetRequiredService<SubscriptionState>().Current, ct).ConfigureAwait(false);
        await updates.ApplyAsync(services.GetRequiredService<ClientUpdateState>().Current, ct).ConfigureAwait(false);
        await services.GetRequiredService<FirewallApplier>().SettleAsync(previous, ct).ConfigureAwait(false);
    }

    private static IResult Refuse(string code, string message, int status = 400) => Results.Json(new { error = code, message, field = ProxyRules.Field(code) }, statusCode: status);
}

/// <summary>
/// Carries proxy settings from the panel.
/// </summary>
public sealed record ProxyRequest(string Name, string Transport, string Host, int Port, string Path,
    bool IsEnabled, string? Certificate = null, string? CertificateKey = null, string? ServerName = null, string? Pin = null, bool? Opened = null, bool? Keep = null, int? ListenPort = null, bool? OriginHttp = null, ProxyTargets? Targets = null, bool? UseCertificate = null, string? HttpMethod = null, int? ProtocolVersion = null, bool? Hosted = null, bool? AllowAnonymous = null, string? UpstreamCredential = null)
{
    public Guid? CreateRequestId { get; init; }
    public string? InitialTokenName { get; init; }

    /// <summary>
    /// Returns the proxy settings.
    /// </summary>
    public TransportProxyEntity Draft(TransportProxyEntity? held = null) => new()
    {
        Name = (Name ?? "").Trim(), Transport = Transport ?? "", Host = (Host ?? "").Trim(), Port = Port,
        ListenPort = ListenPort ?? held?.ListenPort ?? 0, OriginHttp = OriginHttp ?? held?.OriginHttp ?? false, Path = Path ?? "",
        Hosted = Hosted ?? held?.Hosted ?? true,
        UpstreamCredential = UpstreamCredential?.Trim() ?? RetainedCredential(held),
        AllowAnonymous = AllowAnonymous ?? held?.AllowAnonymous ?? false,
        UseCertificate = UseCertificate ?? held?.UseCertificate,
        HttpMethod = HttpMethod ?? held?.HttpMethod ?? "GET",
        ProtocolVersion = ProtocolVersion ?? (Transport == "http" ? 2 : held?.ProtocolVersion ?? 0),
        IsEnabled = IsEnabled, Opened = Opened ?? held?.Opened ?? false, Certificate = Certificate ?? held?.Certificate ?? "", CertificateKey = CertificateKey ?? held?.CertificateKey ?? "",
        ServerName = (ServerName ?? held?.ServerName ?? "").Trim(), Pin = (Pin ?? held?.Pin ?? "").Trim(),
        TargetsJson = TargetSettings(held),
    };

    private string TargetSettings(TransportProxyEntity? held)
    {
        if (Targets is null)
        {
            return held?.TargetsJson ?? ProxyTargetRules.Write(ProxyTargetRules.LocalOnly);
        }

        if (!ProxyTargetRules.TryNormalize(Targets, out var normalized) || normalized is not { Restricted: true, Local: false })
        {
            return ProxyTargetRules.Write(normalized ?? Targets);
        }

        var previous = ProxyTargetRules.Read(held?.TargetsJson);
        var existing = previous is { Restricted: true, Local: false }
            ? previous.Destinations.ToDictionary(target => (target.Host, target.Port), target => target.AllowAnonymous)
            : new Dictionary<(string Host, int Port), bool?>();
        var destinations = normalized.Destinations.Select(target => target with
        {
            AllowAnonymous = target.AllowAnonymous ?? existing.GetValueOrDefault((target.Host, target.Port), false),
        });
        var policy = normalized with { Destinations = [.. destinations] };
        return ProxyTargetRules.Write(policy);
    }

    private string RetainedCredential(TransportProxyEntity? held) =>
        held is not null && !held.Hosted && string.Equals(held.Host, Host?.Trim().Trim('[', ']'), StringComparison.OrdinalIgnoreCase)
            && held.Port == Port && held.Path == Path?.Trim().Trim('/') && held.Transport == Transport
            && (ServerName is null || held.ServerName == ServerName.Trim()) && (Pin is null || held.Pin == Pin.Trim())
            ? held.UpstreamCredential : string.Empty;
}

/// <summary>
/// Describes a proxy without its transport secret.
/// </summary>
public sealed record ProxyResponse(long Id, string Name, string Transport, string Host, int Port, string Path,
    bool IsEnabled, string Certificate, string CertificateKey, string ServerName, string Pin, long? LegacyConfigId, bool Opened, string Fault = "", int ListenPort = 0, bool OriginHttp = false, ProxyTargets? Targets = null, bool? UseCertificate = null, string? HttpMethod = null, int? ProtocolVersion = null, bool? Hosted = null, bool AllowAnonymous = false)
{
    public string? DisplayName { get; init; }
    public UdpTargetSource[]? UdpTargetGrants { get; init; }
    public bool HasUpstreamCredential { get; init; }

    /// <summary>
    /// Returns the public proxy settings.
    /// </summary>
    public static ProxyResponse Of(TransportProxyEntity proxy) => new(
        proxy.Id, proxy.Name, proxy.Transport, proxy.Host, proxy.Port, proxy.Path, proxy.IsEnabled,
        proxy.Certificate, proxy.CertificateKey, proxy.ServerName, proxy.Pin, proxy.LegacyConfigId, proxy.Opened, "", proxy.ListenPort, proxy.OriginHttp, ProxyTargetRules.Read(proxy.TargetsJson), proxy.UseCertificate, proxy.HttpMethod, proxy.ProtocolVersion, proxy.Hosted, proxy.AllowAnonymous)
    {
        HasUpstreamCredential = !proxy.Hosted && proxy.UpstreamCredential.Length > 0,
    };
}

public sealed record ProxyTokenRequest(string Name);

public sealed record ProxyCreationResponse(ProxyResponse Proxy, MintedProxyToken? InitialToken);

internal sealed record MoveProxyRequest(bool Up, long? TargetId = null);
