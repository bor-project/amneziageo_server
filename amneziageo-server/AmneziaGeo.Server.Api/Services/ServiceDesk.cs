using AmneziaGeo.Server.Core.Tls;
using System.Buffers;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Routing.Proxy;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.XHttp;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace AmneziaGeo.Server.Api.Services;

/// <summary>
/// Answers the services of an endpoint: the hello, the legs of a measurement, the subscriptions and the websocket of
/// the tunnel.
/// </summary>
public sealed class ServiceDesk
{
    /// <summary>
    /// The path the hello sits at.
    /// </summary>
    public const string HelloPath = HelloEndpoint.Path;

    /// <summary>
    /// The path the legs of a measurement sit under.
    /// </summary>
    public const string SpeedPath = "/api/speed";

    private const int Chunk = 64 * 1024;

    private readonly IServiceScopeFactory _scopes;

    private readonly SpeedTickets _tickets;

    private readonly IReadOnlyList<IHelloFeature> _features;

    private readonly SubscriptionState _subscriptions;

    private readonly CancellationToken _stopping;

    private readonly JsonSerializerOptions _json;

    private readonly ILogger<ServiceDesk> _logger;

    private readonly RefusalHold _hold;

    private readonly AnswerSlots _slots;

    private readonly SubscriptionCertificates? _certificates;
    private readonly XHttpHost? _xhttp;
    private readonly ProxyHost? _fronts;
    private readonly ClientRoutingUpdates? _routing;

    /// <summary>
    /// ctor
    /// </summary>
    public ServiceDesk(
        IServiceScopeFactory scopes,
        SpeedTickets tickets,
        IEnumerable<IHelloFeature> features,
        SubscriptionState subscriptions,
        IHostApplicationLifetime life,
        IOptions<JsonOptions> json,
        ILogger<ServiceDesk> logger,
        RefusalHold? hold = null,
        AnswerSlots? slots = null,
        SubscriptionCertificates? certificates = null,
        XHttpHost? xhttp = null,
        ProxyHost? fronts = null,
        ClientRoutingUpdates? routing = null)
    {
        ArgumentNullException.ThrowIfNull(life);
        ArgumentNullException.ThrowIfNull(json);

        _scopes = scopes;
        _tickets = tickets;
        _features = [.. features];
        _subscriptions = subscriptions;
        _stopping = life.ApplicationStopping;
        _json = json.Value.SerializerOptions;
        _logger = logger;
        _hold = hold ?? new RefusalHold();
        _slots = slots ?? new AnswerSlots(0);
        _certificates = certificates;
        _xhttp = xhttp;
        _fronts = fronts;
        _routing = routing;
    }

    /// <summary>
    /// Answers one request that reached the services of a port.
    /// </summary>
    public Task AnswerAsync(
        HttpContext context,
        ServicePoint point) => AnswerAsync(context, point, null);

    internal async Task AnswerAsync(
        HttpContext context,
        ServicePoint point,
        RequestDelegate? sharedPanel)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(point);

        var route = Route(context, point);
        var proxyRoute = point.Endpoints.FirstOrDefault(endpoint => endpoint.ProxyId > 0
            && (route == Wanted.XHttp && endpoint.XHttp || route == Wanted.Front && endpoint.WebSocket || route == Wanted.Probe && endpoint.WebSocket)
            && context.Request.Path.StartsWithSegments("/" + endpoint.Path, StringComparison.Ordinal));
        if (route is Wanted.XHttp or Wanted.Front or Wanted.Probe
            && (context.Features.Get<ITlsConnectionFeature>() is null || proxyRoute is { UseCertificate: false } or { OriginHttp: true }))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        switch (route)
        {
            case Wanted.XHttp:
                await XHttpAsync(context, point).ConfigureAwait(false);
                break;
            case Wanted.Probe:
                await ProbeAsync(context, point).ConfigureAwait(false);
                break;
            case Wanted.Front:
                await PassAsync(context, point).ConfigureAwait(false);
                break;
            case Wanted.Hello:
                await HelloEndpoint.ServiceAsync(context, _slots, token => HelloAsync(context, point, token), sharedPanel, _logger)
                    .ConfigureAwait(false);
                break;
            case Wanted.Geo:
                using (var scope = _scopes.CreateScope())
                {
                    await GeoDelivery.WriteAsync(context, scope.ServiceProvider).ConfigureAwait(false);
                }
                break;
            case Wanted.Down:
                await DownAsync(context).ConfigureAwait(false);
                break;
            case Wanted.Up:
                await UpAsync(context).ConfigureAwait(false);
                break;
            case Wanted.Subscription:
                await _slots.AnswerAsync(() => SubscriptionAnswer.WriteAsync(context, _subscriptions.Current, _scopes), context.RequestAborted, context.Response)
                    .ConfigureAwait(false);
                break;
            default:
                if (Upgrades(context))
                {
                    await HoldAsync(context, Refuse(context, point.Names, "no websocket comes under that path")).ConfigureAwait(false);
                }

                context.Response.StatusCode = StatusCodes.Status404NotFound;
                break;
        }
    }

    /// <summary>
    /// Tells whether a request belongs to the services of a port.
    /// </summary>
    public bool Takes(HttpContext context, ServicePoint point)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(point);

        return Route(context, point) != Wanted.None;
    }

    /// <summary>
    /// Tells whether a request asks a port for a websocket none of its endpoints takes.
    /// </summary>
    public bool Strays(HttpContext context, ServicePoint point)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(point);

        return Upgrades(context) && Route(context, point) == Wanted.None;
    }

    private async Task HelloAsync(
        HttpContext context,
        ServicePoint point,
        HelloRequest request)
    {
        var ct = context.RequestAborted;
        var proven = await ProveAsync(request, point, ct).ConfigureAwait(false);
        if (proven.Failure is { } failure)
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, failure).ConfigureAwait(false);

            return;
        }

        var words = Says(request, proven.Shared);
        var admission = await AdmissionAsync(proven.Client!, words, ct).ConfigureAwait(false);
        if (admission is { Restricted: true } && words is { Connect: true, VpnTransport: null }
            && (admission.Error is not null || admission.Secret is null))
        {
            var decision = new HelloOfferBuilder();
            var detail = AdmissionFeature(admission, true);
            decision.Add("admission", detail);
            await ReplyAsync(decision).ConfigureAwait(false);
            return;
        }

        if (words?.VpnTransport is { } transport)
        {
            if (proven.Personal || admission is { Restricted: true })
            {
                var denied = new HelloFailure("vpn-unavailable", "VPN node unavailable");
                await RefuseAsync(context, StatusCodes.Status403Forbidden, denied).ConfigureAwait(false);
                return;
            }

            using var scope = _scopes.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<LinkedVpnTransport>();
            var remote = new HelloPeer(proven.Client!, proven.Endpoint!, proven.Template, context);
            var result = await service.ReadAsync(remote, transport, ct).ConfigureAwait(false);
            if (result is null)
            {
                await RefuseAsync(context, StatusCodes.Status403Forbidden, new HelloFailure("vpn-unavailable", "VPN node unavailable"))
                    .ConfigureAwait(false);
                return;
            }

            var transportOffer = new HelloOfferBuilder();
            transportOffer.Add(LinkedVpnTransport.Feature, result);
            await ReplyAsync(transportOffer).ConfigureAwait(false);
            return;
        }

        var client = await HeardAsync(words, proven, ct).ConfigureAwait(false);
        var peer = new HelloPeer(client, proven.Endpoint!, proven.Template, context);
        var offered = new HelloOfferBuilder();
        if (admission is { Restricted: true })
        {
            var connect = words?.Connect == true;
            var feature = AdmissionFeature(admission, connect);
            offered.Add("admission", feature);
        }

        var sync = await SubscriptionAsync(words?.SubscriptionSync, peer, proven.Personal, admission, ct)
            .ConfigureAwait(false);
        offered.Add(HelloSubscriptionVersion.Feature, sync);

        foreach (var feature in _features)
        {
            if ((proven.Personal && !PersonalFeature(feature.Name)) || sync?.Managed.Contains(feature.Name) == true)
            {
                continue;
            }

            if (await feature.OfferAsync(peer, ct).ConfigureAwait(false) is { } arguments)
            {
                if (arguments is LinkedOffers linked)
                {
                    if (admission is { Restricted: true })
                    {
                        var nodes = linked.Catalog.Nodes.Where(node => node.Role is "updates" or "proxy").ToArray();
                        var catalog = linked.Catalog with { Nodes = nodes };
                        offered.Add(feature.Name, catalog);
                        continue;
                    }

                    offered.Add(feature.Name, linked.Catalog);
                    if (linked.Vpn.Entries.Length > 0)
                    {
                        offered.Add(LinkedVpn.Feature, linked.Vpn);
                    }

                    if (linked.Access.Entries.Length > 0)
                    {
                        offered.Add("linkedProfileAccess", linked.Access);
                    }
                }
                else
                {
                    offered.Add(feature.Name, arguments);
                }
            }
        }

        if (proven.Personal)
        {
            using var scope = _scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ClientStore>();
            var current = await store.HelloAccessAsync(client, ct).ConfigureAwait(false);
            if (current != ClientHelloAccess.Personal)
            {
                var denied = new HelloFailure("unknown-peer", "the endpoint carries no such peer");
                await RefuseAsync(context, StatusCodes.Status403Forbidden, denied).ConfigureAwait(false);
                return;
            }
        }

        await ReplyAsync(offered).ConfigureAwait(false);

        Task ReplyAsync(HelloOfferBuilder features)
        {
            var offer = features.Build(proven.Client!.Name);
            var body = JsonSerializer.SerializeToUtf8Bytes(offer, _json);
            var nonce = Trim(request.Nonce);
            var answer = PeerToken.Seal(proven.Shared, nonce, body);
            context.Response.Headers.CacheControl = "no-store";
            return WriteAsync(context, StatusCodes.Status200OK, answer);
        }
    }

    private async Task<HelloSubscriptionVersion?> SubscriptionAsync(
        HelloSubscriptionProbe? probe,
        HelloPeer peer,
        bool personal,
        AdmissionResult? admission,
        CancellationToken ct)
    {
        if (probe is null || !(personal ? probe.IsPersonal : probe.IsMixed && peer.Client.PrivateKey.Length > 0))
        {
            return null;
        }

        var scope = _scopes.CreateAsyncScope();
        await using var disposal = scope.ConfigureAwait(false);
        var service = scope.ServiceProvider.GetService<HelloSubscriptions>();
        if (service is null)
        {
            return null;
        }

        var binding = ConfigItems.Id(peer.Client.Id);
        if (personal)
        {
            var endpoint = ConfigItems.Id(peer.Endpoint.Id);
            var target = new PersonalHelloTarget(AccessProtocol.Awg, endpoint, binding);
            return await service.PersonalAsync(peer.Context, probe, target, ct).ConfigureAwait(false);
        }

        var restricted = admission?.Restricted == true;
        return await service.MixedAsync(peer.Context, probe, peer.Client.SubscriptionId, binding, restricted, ct)
            .ConfigureAwait(false);
    }

    private async Task<AdmissionResult?> AdmissionAsync(
        TunnelClient client,
        Said? words,
        CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var access = scope.ServiceProvider.GetService<ProfileAdmission>();
        if (access is null)
        {
            return null;
        }

        var id = client.Id.ToString(CultureInfo.InvariantCulture);
        if (words is not { Connect: true, VpnTransport: null })
        {
            return await access.ReadAsync("awg", id, ct).ConfigureAwait(false);
        }

        var native = words.Client == "AmneziaGeo";
        return await access.AdmitAsync("awg", id, words.Hwid, native, true, ct).ConfigureAwait(false);
    }

    private static object AdmissionFeature(AdmissionResult decision, bool connect)
    {
        var error = connect ? decision.Error : null;
        var credential = connect && error is null ? decision.Secret : null;
        if (connect && credential is null)
        {
            error ??= "access-unavailable";
        }

        return new { decision.BindDevice, decision.AmneziaGeoOnly, error, credential };
    }

    private static bool PersonalFeature(string name) =>
        name is FeatureNames.WebSocket or FeatureNames.Proxies or "proxiesV2" or FeatureNames.Inbound
            or "inboundAccess" or FeatureNames.Disconnect or FeatureNames.Routing or FeatureNames.Speed
            or FeatureNames.Inside or FeatureNames.Services or FeatureNames.Sources or FeatureNames.Presets
            or FeatureNames.Dns or FeatureNames.Updates or FeatureNames.Default or FeatureNames.Update
            or ProfileRoutes.Feature;

    // Keeps whether the application of a client takes the signal to disconnect, as its hello says.
    private async Task<TunnelClient> HeardAsync(Said? words, Proven proven, CancellationToken ct)
    {
        var client = proven.Client!;
        _routing?.Note(client, words?.TakesRoutingSignal == true);
        var refused = words is { Disconnect: false };
        if (client.DisconnectRefused == refused)
        {
            return client;
        }

        using var scope = _scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ClientStore>().NoteRefusalAsync(client.Id, refused, ct).ConfigureAwait(false);
        if (refused)
        {
            _logger.LogInformation("the application of {Client} says it takes no signal to disconnect", client.Name);
        }
        else
        {
            _logger.LogInformation("the application of {Client} says it takes the signal to disconnect again", client.Name);
        }

        return client with { DisconnectRefused = refused };
    }

    // Opens what a hello says about its application; null when it says nothing the keys of the client hold.
    private Said? Says(HelloRequest request, byte[] shared)
    {
        if (request.Says is not { Iv: not null, Data: not null } words
            || PeerToken.Open(shared, Trim(request.Nonce), words, PeerToken.SaysContext) is not { } body)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Said>(body, _json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Hands a websocket to the front of the endpoint its path names; a path two endpoints share lets nothing in.
    private async Task PassAsync(HttpContext context, ServicePoint point)
    {
        var named = point.Endpoints.Where(one => one.WebSocket && Under(context.Request.Path, one.Path)).ToList();
        var modern = context.Request.Headers.ContainsKey("X-AmneziaGeo-Target");
        named = named.Where(endpoint => modern ? endpoint.ProxyId > 0 : endpoint.ProxyId == 0).ToList();
        if (named.Count != 1)
        {
            await HoldAsync(context, Refuse(context, string.Join(", ", named.Select(one => one.Name)), "shared-path")).ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status404NotFound;

            return;
        }

        var lease = default(ProxyLease?);
        if (named[0].ProxyId > 0 && _fronts is not null)
        {
            _fronts.TryLease(named[0].Name, out lease);
        }

        if (named[0].ProxyId == 0 && named[0].PolicyProxyId > 0 && _fronts is not null)
        {
            _fronts.TryLegacyLease(named[0].PolicyProxyId, out lease);
        }

        using var held = lease;
        using var lifetime = held is not null ? CancellationTokenSource.CreateLinkedTokenSource(_stopping, held.Stopped) : null;
        var stopped = lifetime?.Token ?? _stopping;
        if (named[0].ProxyId > 0)
        {
            var proxy = await UsableProxyAsync(context, named[0]).ConfigureAwait(false);
            if (proxy is null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var targets = await TargetsAsync(proxy, context.RequestAborted).ConfigureAwait(false);
            var anonymous = proxy.AllowAnonymous;
            if (targets is { Restricted: true })
            {
                var protocols = context.Request.Headers.SecWebSocketProtocol.ToString();
                if (!ProxyWsTarget.TryRead(protocols, out var target) || target is null)
                {
                    await XHttpProbe.RefuseAsync(context, 400, "bad-proxy-target").ConfigureAwait(false);
                    return;
                }

                if (!ProxyTargetRules.Allows(targets, target.Host, target.Port))
                {
                    await XHttpProbe.RefuseAsync(context, 403, "proxy-target-denied").ConfigureAwait(false);
                    return;
                }

                anonymous = ProxyTargetRules.AllowsAnonymous(targets, target.Host, target.Port, proxy.AllowAnonymous);
            }

            if (!await AllowsBearerAsync(context, proxy, anonymous).ConfigureAwait(false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        if (named[0].ProxyId == 0 && named[0].PolicyProxyId > 0)
        {
            using var scope = _scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<TransportProxyStore>();
            var proxy = await store.FindAsync(named[0].PolicyProxyId, context.RequestAborted).ConfigureAwait(false);
            if (proxy is not { IsEnabled: true, UsesTls: true }
                || !Usable(scope.ServiceProvider, proxy, context.Connection.LocalIpAddress) || proxy.LegacyConfigId != named[0].ConfigId)
            {
                await XHttpProbe.RefuseAsync(context, 403, "proxy-target-denied").ConfigureAwait(false);
                return;
            }

            var target = named[0].Target;
            var targets = await store.TargetsAsync(proxy, context.RequestAborted).ConfigureAwait(false);
            if (!ProxyTargetRules.Allows(targets, ProxyDefaults.Loopback, target))
            {
                await XHttpProbe.RefuseAsync(context, 403, "proxy-target-denied").ConfigureAwait(false);
                return;
            }

            var anonymous = ProxyTargetRules.AllowsAnonymous(targets, ProxyDefaults.Loopback, target, fallback: true);
            if (!await AllowsBearerAsync(context, proxy, anonymous).ConfigureAwait(false))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        if ((named[0].ProxyId > 0 || named[0].PolicyProxyId > 0) && held is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        if (stopped.IsCancellationRequested)
        {
            context.Abort();
            return;
        }

        var refused = await FrontRelay.PassAsync(context, named[0].Front, stopped).ConfigureAwait(false);
        if (stopped.IsCancellationRequested)
        {
            context.Abort();
            return;
        }

        if (refused is null)
        {
            return;
        }

        var noted = Refuse(context, named[0].Name, refused.Reason, refused.Down);
        if (refused.Down)
        {
            refused = await AgainAsync(context, named[0].Front, refused, noted, stopped).ConfigureAwait(false);
        }
        else
        {
            await HoldAsync(context, noted).ConfigureAwait(false);
        }

        if (refused is not null)
        {
            context.Response.StatusCode = refused.Status;
        }
    }

    private async Task XHttpAsync(HttpContext context, ServicePoint point)
    {
        var endpoints = point.Endpoints.Where(endpoint => endpoint.XHttp && Under(context.Request.Path, endpoint.Path)).ToList();
        if (endpoints.Count != 1 || context.Features.Get<ITlsConnectionFeature>() is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var endpoint = endpoints[0];
        if (!XHttpRelay.Accepts(context, endpoint.HttpMethod))
        {
            return;
        }

        if (_xhttp is null || !_xhttp.TryLease(endpoint.ProxyId, out var lease))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var held = lease;
        if (!XHttpRelay.AllowsRequest(context, _xhttp, endpoint.ProxyId, endpoint.Path))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await XHttpRelay.PassAsync(context, endpoint.Front, _logger, held.Stopped, endpoint.HttpMethod).ConfigureAwait(false);
    }

    private async Task ProbeAsync(HttpContext context, ServicePoint point)
    {
        var endpoints = point.Endpoints.Where(endpoint => endpoint.ProxyId > 0 && endpoint.WebSocket
            && XHttpProbe.Nonce(context.Request.Path, endpoint.Path, out _)).ToArray();
        if (endpoints.Length != 1 || !XHttpProbe.Nonce(context.Request.Path, endpoints[0].Path, out var nonce))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await ProbeAsync(context, endpoints[0], nonce).ConfigureAwait(false);
    }

    private async Task ProbeAsync(HttpContext context, ServiceEndpoint endpoint, string nonce)
    {
        var proxy = default(TransportProxyEntity?);
        var targets = (ProxyTargets?)ProxyTargetRules.Denied;
        var anonymousRequest = context.Request.Headers.Authorization.Count == 0;
        async Task<bool> Authorized()
        {
            proxy = await UsableProxyAsync(context, endpoint).ConfigureAwait(false);
            if (proxy is null)
            {
                return false;
            }

            targets = await TargetsAsync(proxy, context.RequestAborted).ConfigureAwait(false);
            var canBeAnonymous = ProxyTargetRules.HasAnonymousTargets(targets, proxy.AllowAnonymous);
            return await AllowsBearerAsync(context, proxy, canBeAnonymous).ConfigureAwait(false);
        }

        bool AllowsTarget(ProxyDestination destination) => !anonymousRequest
            || ProxyTargetRules.AllowsAnonymous(targets, destination.Host, destination.Port, proxy?.AllowAnonymous == true);

        var lease = default(ProxyLease?);
        var running = endpoint.XHttp
            ? _xhttp is not null && _xhttp.TryLease(endpoint.ProxyId, out lease)
            : _fronts is not null && _fronts.TryLease(endpoint.Name, out lease)
                && (await _fronts.StateAsync(endpoint.Name, context.RequestAborted).ConfigureAwait(false)).IsRunning;
        using var held = lease;
        bool Current() => held is not null && !held.Stopped.IsCancellationRequested
            && (endpoint.XHttp ? _xhttp?.CanRelay(endpoint.ProxyId) == true : _fronts?.CanRelay(endpoint.Name) == true);
        await XHttpProbe.AnswerAsync(context, nonce, Authorized, running,
            () => targets, endpoint.XHttp ? "xhttp" : "websocket", Current, AllowsTarget).ConfigureAwait(false);
    }

    private async Task<ProxyTargets?> TargetsAsync(TransportProxyEntity proxy, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TransportProxyStore>().TargetsAsync(proxy, ct).ConfigureAwait(false);
    }

    private async Task<TransportProxyEntity?> UsableProxyAsync(HttpContext context, ServiceEndpoint endpoint)
    {
        using var scope = _scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TransportProxyStore>();
        var proxy = await store.FindAsync(endpoint.ProxyId, context.RequestAborted).ConfigureAwait(false);
        var localAddress = context.Connection.LocalIpAddress;
        return proxy is { IsEnabled: true, UsesTls: true } && Usable(scope.ServiceProvider, proxy, localAddress) ? proxy : null;
    }

    private async Task<bool> AllowsBearerAsync(HttpContext context, TransportProxyEntity proxy, bool anonymous)
    {
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count == 0)
        {
            return anonymous;
        }

        if (authorization.Count != 1 || authorization[0] is not { Length: > 0 } token)
        {
            return false;
        }

        using var scope = _scopes.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TransportProxyStore>();
        var credentials = await store.CredentialsAsync(proxy, context.RequestAborted).ConfigureAwait(false);
        return ProxyAccess.ValidBearer(credentials, token);
    }

    private static bool Usable(IServiceProvider services, TransportProxyEntity proxy, System.Net.IPAddress? localAddress)
    {
        var panel = services.GetService<PanelSettings>() ?? new PanelSettings();
        var options = services.GetService<WebOptions>() ?? new WebOptions();
        return AmneziaGeo.Server.Api.Proxies.ProxySecurity.Check(proxy, Listening.Chain(options, panel), Listening.Key(options, panel),
            selection: services.GetService<CertificateSelection>(), localAddress: localAddress) is null;
    }

    // Counts a websocket refused to an address and writes down the start of a row and the start of the holding.
    private RefusalNote Refuse(HttpContext context, string endpoint, string reason, bool down = false)
    {
        var address = context.Connection.RemoteIpAddress;
        var noted = _hold.Note(address, down);
        if (noted.First)
        {
            _logger.LogInformation("the websocket of {Endpoint} was refused to {Address}: {Reason}", endpoint, address, reason);
        }

        if (noted.Begins)
        {
            _logger.LogWarning(
                "{Address} keeps asking for the websocket of {Endpoint} and is refused ({Reason}), {Count} times in {Seconds} s; each answer to it now waits {Wait} s",
                address,
                endpoint,
                reason,
                noted.Count,
                (int)noted.Lasted.TotalSeconds,
                (int)noted.Wait.TotalSeconds);
        }

        return noted;
    }

    // Holds the answer to a refused websocket for the wait it was given.
    private async Task HoldAsync(HttpContext context, RefusalNote noted)
    {
        if (noted.Wait <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
            await _hold.WaitAsync(noted.Wait, ended.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _hold.Left(context.Connection.RemoteIpAddress);
        }
    }

    // Holds the answer to a websocket whose front is down and hands it to the front again at every step of the wait.
    private async Task<FrontRefusal?> AgainAsync(HttpContext context, int front, FrontRefusal refused, RefusalNote noted, CancellationToken stopping)
    {
        if (noted.Wait <= TimeSpan.Zero)
        {
            return refused;
        }

        var address = context.Connection.RemoteIpAddress;
        var left = false;
        void Leave()
        {
            if (!left)
            {
                left = true;
                _hold.Left(address);
            }
        }

        try
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            var last = refused;
            for (var waited = TimeSpan.Zero; waited < noted.Wait && last is { Down: true }; waited += RefusalHold.Step)
            {
                await _hold.WaitAsync(RefusalHold.Step, ended.Token).ConfigureAwait(false);
                last = await FrontRelay.PassAsync(context, front, stopping, Leave).ConfigureAwait(false);
            }

            return last;
        }
        catch (OperationCanceledException)
        {
            return refused;
        }
        finally
        {
            Leave();
        }
    }

    // Tells what the services of a port make of a request.
    private Wanted Route(HttpContext context, ServicePoint point)
    {
        var path = context.Request.Path;
        var method = context.Request.Method;
        if (point.Endpoints.Any(one => one.WebSocket && Under(path, one.Path)) && Upgrades(context))
        {
            return Wanted.Front;
        }

        if (point.Endpoints.Any(one => one.XHttp && Under(path, one.Path)))
        {
            return Wanted.XHttp;
        }

        if (point.Endpoints.Any(one => one.ProxyId > 0 && one.WebSocket && XHttpProbe.Nonce(path, one.Path, out _)))
        {
            return Wanted.Probe;
        }

        if (path.Equals(HelloPath, StringComparison.Ordinal) && HttpMethods.IsPost(method))
        {
            return Wanted.Hello;
        }

        if (path.Equals(SpeedPath + "/down", StringComparison.Ordinal) && HttpMethods.IsGet(method))
        {
            return Wanted.Down;
        }

        if (path.Equals(SpeedPath + "/up", StringComparison.Ordinal) && HttpMethods.IsPost(method))
        {
            return Wanted.Up;
        }

        if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
            && GeoDelivery.IsPath(path)
            && (context.Request.IsHttps || PlainInside.Reaches(context, point)))
        {
            return Wanted.Geo;
        }

        var subscriptions = _subscriptions.Current;
        var asked = SubscriptionAnswer.Asked(path, subscriptions)
            ?? SubscriptionAnswer.AskedHold(path, subscriptions)
            ?? SubscriptionAnswer.AskedConfig(path, subscriptions)?.Subscription;

        return subscriptions.IsEnabled
            && (!subscriptions.Separate || subscriptions.Port == point.Port)
            && (asked is not null || SubscriptionAnswer.IsPersonal(path, subscriptions)
                || SubscriptionAnswer.IsGeo(path, subscriptions))
            && _certificates?.OnRequest(context).IsGood != false
            ? Wanted.Subscription
            : Wanted.None;
    }

    // Tells whether a request comes under the path of a websocket.
    private static bool Under(PathString path, string socket) =>
        path.StartsWithSegments("/" + socket, StringComparison.Ordinal);

    // Tells whether a request asks for its connection to be switched to another protocol.
    private static bool Upgrades(HttpContext context) =>
        context.Features.Get<IHttpUpgradeFeature>() is { IsUpgradableRequest: true };

    // Proves the token of a hello and takes its nonce, which holds once.
    private async Task<Proven> ProveAsync(HelloRequest request, ServicePoint point, CancellationToken ct)
    {
        var key = Trim(request.Key);
        var nonce = Trim(request.Nonce);
        if (!Curve25519.IsKey(key))
        {
            return Proven.No(new HelloFailure("bad-key", "the key is not a key of 32 bytes in base64"));
        }

        if (!PeerToken.IsNonce(nonce))
        {
            return Proven.No(new HelloFailure("bad-nonce", "the nonce is not 16 bytes in base64"));
        }

        var now = _tickets.Now;
        if (!PeerToken.Fresh(request.Time, now))
        {
            return Proven.No(new HelloFailure("stale-time", "the token was counted too far from the clock of the server", now.ToUnixTimeSeconds()));
        }

        using var scope = _scopes.CreateScope();
        var clients = scope.ServiceProvider.GetRequiredService<ClientStore>();
        var client = await clients.FindByKeyAsync(key, ct).ConfigureAwait(false);
        if (client is null || !client.IsEnabled || point.Of(client.ConfigId) is null)
        {
            return Proven.No(new HelloFailure("unknown-peer", "the endpoint carries no such peer"));
        }

        var endpoint = await scope.ServiceProvider.GetRequiredService<ConfigStore>().FindAsync(client.ConfigId, ct).ConfigureAwait(false);
        if (endpoint is null || !endpoint.IsEnabled)
        {
            return Proven.No(new HelloFailure("unknown-peer", "the endpoint of that peer is not up"));
        }

        var shared = PeerToken.Shared(endpoint.PrivateKey, client.PublicKey);
        if (CryptographicOperations.FixedTimeEquals(shared, new byte[Curve25519.KeySize])
            || !PeerToken.Holds(shared, key, request.Time, nonce, Trim(request.Proof)))
        {
            return Proven.No(new HelloFailure("bad-proof", "the token does not come from the key of that peer"));
        }

        if (!_tickets.Takes(nonce))
        {
            return Proven.No(new HelloFailure("replayed", "that token was already taken"));
        }

        var access = await clients.HelloAccessAsync(client, ct).ConfigureAwait(false);
        if (access == ClientHelloAccess.Denied)
        {
            var denied = new HelloFailure("unknown-peer", "the endpoint carries no such peer");
            return Proven.No(denied);
        }

        var personal = access == ClientHelloAccess.Personal;
        if (personal)
        {
            client = client with { SubscriptionId = string.Empty };
        }

        var template = await scope.ServiceProvider.GetRequiredService<TemplateStore>()
            .EffectiveAsync(client.TemplateId, ct).ConfigureAwait(false);

        return new Proven(client, endpoint, template, shared, null, personal);
    }

    private async Task DownAsync(HttpContext context)
    {
        if (_tickets.Find(context.Request.Query["ticket"]) is not { } ticket)
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, new HelloFailure("unknown-ticket", "that pass is not one of ours"))
                .ConfigureAwait(false);

            return;
        }

        if (!_tickets.Enter(ticket.Value))
        {
            await RefuseAsync(context, StatusCodes.Status429TooManyRequests, new HelloFailure("measuring", "that pass is already measuring"))
                .ConfigureAwait(false);

            return;
        }

        try
        {
            var asked = long.TryParse(context.Request.Query["bytes"], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                ? count
                : SpeedTickets.DefaultBytes;
            var size = Math.Clamp(asked, 1, SpeedTickets.MaxBytes);
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = size;
            context.Response.Headers.CacheControl = "no-store";

            var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
            try
            {
                Array.Clear(buffer);
                for (var left = size; left > 0 && !context.RequestAborted.IsCancellationRequested;)
                {
                    var step = (int)Math.Min(left, Chunk);
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, step), context.RequestAborted).ConfigureAwait(false);
                    left -= step;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
        finally
        {
            _tickets.Leave(ticket.Value);
        }
    }

    private async Task UpAsync(HttpContext context)
    {
        if (_tickets.Find(context.Request.Query["ticket"]) is not { } ticket)
        {
            await RefuseAsync(context, StatusCodes.Status403Forbidden, new HelloFailure("unknown-ticket", "that pass is not one of ours"))
                .ConfigureAwait(false);

            return;
        }

        if (!_tickets.Enter(ticket.Value))
        {
            await RefuseAsync(context, StatusCodes.Status429TooManyRequests, new HelloFailure("measuring", "that pass is already measuring"))
                .ConfigureAwait(false);

            return;
        }

        var taken = 0L;
        var buffer = ArrayPool<byte>.Shared.Rent(Chunk);
        try
        {
            while (taken < SpeedTickets.MaxBytes)
            {
                var step = await context.Request.Body
                    .ReadAsync(buffer.AsMemory(0, Chunk), context.RequestAborted)
                    .ConfigureAwait(false);
                if (step == 0)
                {
                    break;
                }

                taken += step;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _tickets.Leave(ticket.Value);
        }

        context.Response.Headers.CacheControl = "no-store";
        await WriteAsync(context, StatusCodes.Status200OK, new { bytes = taken }).ConfigureAwait(false);
    }

    private Task RefuseAsync(HttpContext context, int status, HelloFailure failure) =>
        WriteAsync(context, status, failure);

    private async Task WriteAsync<T>(HttpContext context, int status, T value)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(value, _json, context.RequestAborted).ConfigureAwait(false);
    }

    private static string Trim(string? value) => value is null ? string.Empty : value.Trim();

    // What the services of a port make of a request.
    private enum Wanted
    {
        Probe = 7,
        None = 0,
        XHttp = 6,
        Front = 1,
        Hello = 2,
        Down = 3,
        Up = 4,
        Subscription = 5,
        Geo = 8,
    }

    // What an application says about itself with its hello.
    private sealed record Said(
        bool? Disconnect,
        bool TakesRoutingSignal,
        VpnTransportRequest? VpnTransport = null,
        bool Connect = false,
        string? Hwid = null,
        string? Client = null,
        HelloSubscriptionProbe? SubscriptionSync = null);

    // The client behind a token and what it shares with its endpoint, or why the token was refused.
    private sealed record Proven(
        TunnelClient? Client,
        ServerConfig? Endpoint,
        ClientTemplate? Template,
        byte[] Shared,
        HelloFailure? Failure,
        bool Personal = false)
    {
        public static Proven No(HelloFailure failure) => new(null, null, null, [], failure);
    }
}
