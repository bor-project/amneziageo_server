using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Dns;

namespace AmneziaGeo.Server.Api.Services;

internal sealed class ProfileRoutesOffer : IHelloFeature
{
    private readonly IServiceScopeFactory _scopes;
    private readonly DnsState _state;

    /// <summary>
    /// ctor
    /// </summary>
    public ProfileRoutesOffer(IServiceScopeFactory scopes, DnsState state)
    {
        _scopes = scopes;
        _state = state;
    }

    public string Name => ProfileRoutes.Feature;

    public async ValueTask<object?> OfferAsync(HelloPeer peer, CancellationToken ct)
    {
        if (!ProfileRoutes.Requested(peer.Context))
        {
            return null;
        }

        using var scope = _scopes.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        var store = services.GetRequiredService<DnsStore>();
        var versions = new ProfileRouteVersions(db);
        var held = await store.ReadAsync(ct).ConfigureAwait(false);
        var handing = _state.Handing ?? held with { IsEnabled = false };
        var chosen = _state.Chosen ?? held;
        var names = DnsHandout.For(peer.Endpoint, handing, _state.KeptOut);
        var offered = DnsHandout.For(peer.Endpoint, chosen, _state.KeptOut);
        var line = ClientText.Dns(peer.Endpoint, peer.Client, peer.Template, names, offered, held.Files);
        var set = Network(peer.Endpoint, peer.Client, peer.Template, line, _state.IsRunning);
        var onDemand = peer.Template?.RoutesOnDemand == true;
        var key = $"awg/{peer.Endpoint.Id}/{peer.Client.Id}";
        var routes = await ProfileRoutes.PublishAsync(versions, key, set, onDemand, ct).ConfigureAwait(false);
        return routes.Conditional(peer.Context);
    }

    internal static RouteSet Network(
        ServerConfig endpoint,
        TunnelClient client,
        ClientTemplate? template,
        ClientDns line,
        bool running)
    {
        var addresses = ClientText.Routed(endpoint, client, template, line);
        var fake = line.From == DnsFrom.StandIns && running;
        var pools = fake ? new[] { TemplateDefaults.StandIns } : [];
        return new RouteSet(addresses, line.Servers, pools);
    }
}
