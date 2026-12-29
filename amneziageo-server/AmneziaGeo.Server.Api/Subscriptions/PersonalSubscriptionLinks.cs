using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class PersonalSubscriptionLinks
{
    private readonly SubscriptionState _state;
    private readonly LocalComponents _components;
    private readonly PersonalOwnerRegistry _owners;
    private readonly PersonalDeviceRegistry _devices;
    private readonly FederationStore _servers;
    private readonly PanelSettings _running;
    private readonly SubscriptionCertificates? _certificates;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalSubscriptionLinks(
        SubscriptionState state,
        LocalComponents components,
        PersonalOwnerRegistry owners,
        PersonalDeviceRegistry devices,
        FederationStore servers,
        PanelSettings running,
        SubscriptionCertificates? certificates = null)
    {
        _state = state;
        _components = components;
        _owners = owners;
        _devices = devices;
        _servers = servers;
        _running = running;
        _certificates = certificates;
    }

    internal bool Current(SubscriptionSettings settings) =>
        settings.IsEnabled && _components.Roles.Subscriptions && ReferenceEquals(settings, _state.Current);

    /// <summary>
    /// Формирует ссылку для явного подключения подписки.
    /// </summary>
    internal async Task<string?> InvitationAsync(
        Guid ownerId,
        Guid deviceId,
        string host,
        CancellationToken ct)
    {
        var settings = _state.Current;
        if (!Current(settings))
        {
            return null;
        }

        var owner = await _owners.FindAsync(ownerId, ct).ConfigureAwait(false);
        if (owner is not { Enabled: true, Published: true })
        {
            return null;
        }

        var domain = SubscriptionAnswer.Name(settings, _running, host);
        var root = SubscriptionAnswer.PersonalRoot(settings, owner.SubscriptionId);
        var address = Address(settings, domain, root);
        if (address is null)
        {
            return null;
        }

        var identity = await _servers.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var key = FederationSignatures.PublicKey(identity);
        var token = await _devices.ReadTokenAsync(owner.Id, deviceId, ct).ConfigureAwait(false);
        return token is not null && Current(settings)
            ? $"{address}#ag2.{identity.ServerId:D}.{key}.{token}"
            : null;
    }

    internal PersonalPublisher Publisher(
        SubscriptionSettings settings,
        Guid issuer,
        Guid subscription,
        string host,
        bool includeMirrors)
    {
        var domain = SubscriptionAnswer.Name(settings, _running, host);
        var root = SubscriptionAnswer.PersonalRoot(settings, subscription);
        var mirrors = new List<string>();
        if (includeMirrors)
        {
            foreach (var alias in settings.Domains.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (Address(settings, alias, root) is { } address)
                {
                    mirrors.Add(address);
                }
            }
        }

        return new PersonalPublisher(issuer, domain, root, mirrors);
    }

    private string? Address(
        SubscriptionSettings settings,
        string domain,
        string root)
    {
        if (_certificates is null || Uri.CheckHostName(domain) == UriHostNameType.Unknown)
        {
            return null;
        }

        var port = settings.Separate ? settings.Port : _running.Port;
        var uri = new UriBuilder(Uri.UriSchemeHttps, domain, port, root) { Query = "format=mixed" };
        var address = uri.Uri.AbsoluteUri;
        return _certificates.Of(address).IsGood ? address : null;
    }
}
