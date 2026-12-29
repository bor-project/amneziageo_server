using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;

namespace AmneziaGeo.Server.Api.Outbounds;

/// <summary>
/// Применяет изменения доступа к выходам связанного сервера.
/// </summary>
internal sealed class LinkedOutboundAccess : IFederationAccessChanges
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IHostApplicationLifetime _lifetime;

    /// <summary>
    /// ctor
    /// </summary>
    public LinkedOutboundAccess(
        IServiceScopeFactory scopes,
        IHostApplicationLifetime lifetime)
    {
        _scopes = scopes;
        _lifetime = lifetime;
    }

    public async Task ReconcileAsync(Guid peerId)
    {
        var scope = _scopes.CreateAsyncScope();
        await using var disposal = scope.ConfigureAwait(false);
        var services = scope.ServiceProvider;
        var ct = _lifetime.ApplicationStopping;
        var host = services.GetRequiredService<OutboundHost>();
        var store = services.GetRequiredService<OutboundStore>();
        using (await host.HoldAsync(ct).ConfigureAwait(false))
        {
            var outbounds = await store.ListAsync(ct).ConfigureAwait(false);
            var linked = outbounds.Where(item => item.Kind == OutboundKind.Xray
                && item.XrayPeer == peerId && item.IsEnabled).ToArray();
            if (linked.Length == 0)
            {
                return;
            }

            foreach (var outbound in linked)
            {
                if (!outbound.XrayAllowed)
                {
                    await host.WithdrawAsync(outbound, ct).ConfigureAwait(false);
                }
                else if (await host.MendAsync(outbound, ct).ConfigureAwait(false))
                {
                    var probes = services.GetRequiredService<ProbeRunner>();
                    await probes.RunAsync(outbound, ct).ConfigureAwait(false);
                }
            }

            await host.FirewallAsync(outbounds, ct).ConfigureAwait(false);
            var routes = services.GetRequiredService<RouteApplier>();
            await routes.ApplyAsync(ct).ConfigureAwait(false);
        }

        var xray = services.GetService<XrayRouteService>();
        if (xray is not null && !await xray.FollowAsync(ct).ConfigureAwait(false))
        {
            throw new XrayFailure("xray-routing-incompatible");
        }
    }
}
