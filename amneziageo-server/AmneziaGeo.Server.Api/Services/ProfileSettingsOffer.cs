using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Services;

internal sealed class ProfileSettingsOffer : IHelloFeature
{
    private readonly IServiceScopeFactory _scopes;

    /// <summary>
    /// ctor
    /// </summary>
    public ProfileSettingsOffer(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public string Name => ClientSettingsSnapshot.Feature;

    public async ValueTask<object?> OfferAsync(HelloPeer peer, CancellationToken ct)
    {
        if (!ClientSettingsSnapshot.Requested(peer.Context))
        {
            return null;
        }

        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var json = await PersonalAwgBindings.Independent(db).AsNoTracking()
            .Where(item => item.Id == peer.Client.Id && item.ConfigId == peer.Endpoint.Id
                && item.IsEnabled && item.PublicKey == peer.Client.PublicKey)
            .Select(item => item.ClientSettingsJson).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        var store = scope.ServiceProvider.GetRequiredService<FederationStore>();
        var issuer = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        var profile = $"awg/{peer.Endpoint.Id}/{peer.Client.Id}";
        return PublishedSettings.For(issuer, profile, "awg", json);
    }
}
