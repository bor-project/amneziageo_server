using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

/// <summary>
/// Lists the available formats of an ordinary subscription.
/// </summary>
public sealed record SubscriptionViews(string Awg, string Xray, string Mixed)
{
    internal static readonly SubscriptionViews Empty = new("", "", "");
}

internal interface IXraySubscriptionCatalog
{
    Task<HashSet<string>> AvailableAsync(string[] ids, CancellationToken ct);
}

internal sealed class SubscriptionViewReader
{
    private readonly AppDbContext _db;
    private readonly SubscriptionState _state;
    private readonly PanelSettings _panel;
    private readonly SubscriptionCertificates _certificates;
    private readonly CertificateSelection? _selection;
    private readonly IXraySubscriptionCatalog? _xray;

    /// <summary>
    /// ctor
    /// </summary>
    public SubscriptionViewReader(
        AppDbContext db,
        SubscriptionState state,
        PanelSettings panel,
        SubscriptionCertificates certificates,
        CertificateSelection? selection = null,
        IXraySubscriptionCatalog? xray = null)
    {
        _db = db;
        _state = state;
        _panel = panel;
        _certificates = certificates;
        _selection = selection;
        _xray = xray;
    }

    internal async Task<SubscriptionViews> ForAwgAsync(
        string id,
        string address,
        bool endpointEnabled,
        HttpRequest request,
        CancellationToken ct)
    {
        var settings = _state.Current;
        if (!settings.IsEnabled || address.Length == 0 || !ClientRules.IsSubscription(id))
        {
            return SubscriptionViews.Empty;
        }

        var ids = new[] { id };
        if (!settings.Separate && !endpointEnabled)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var source) || !_certificates.Of(address).IsGood)
            {
                return SubscriptionViews.Empty;
            }

            var alternatives = await ReadAsync(ids, settings, request, source.Port, ct).ConfigureAwait(false);
            return alternatives.GetValueOrDefault(id, SubscriptionViews.Empty);
        }

        var awg = await Endpoints(ids).AnyAsync(ct).ConfigureAwait(false);
        var available = _xray is null ? [] : await _xray.AvailableAsync(ids, ct).ConfigureAwait(false);
        var xray = available.Contains(id);
        return OnServices(address, awg, xray);
    }

    private static SubscriptionViews OnServices(string address, bool awg, bool xray)
    {
        var original = awg ? address : string.Empty;
        var xrayOnly = xray ? address + "?format=xray" : string.Empty;
        var mixed = awg && xray ? address + "?format=mixed" : string.Empty;
        return new SubscriptionViews(original, xrayOnly, mixed);
    }

    internal Task<Dictionary<string, SubscriptionViews>> ForXrayAsync(
        IEnumerable<string> subscriptions,
        HttpRequest request,
        CancellationToken ct)
    {
        var ids = subscriptions.Where(ClientRules.IsSubscription).Distinct(StringComparer.Ordinal).ToArray();
        return ReadAsync(ids, _state.Current, request, null, ct);
    }

    private async Task<Dictionary<string, SubscriptionViews>> ReadAsync(
        string[] ids,
        SubscriptionSettings settings,
        HttpRequest request,
        int? disabledPort,
        CancellationToken ct)
    {
        if (!settings.IsEnabled || ids.Length == 0)
        {
            return [];
        }

        var endpoints = await Endpoints(ids).ToArrayAsync(ct).ConfigureAwait(false);
        var byId = endpoints.ToLookup(row => row.SubscriptionId, row => row.Endpoint);
        var available = _xray is null ? [] : await _xray.AvailableAsync(ids, ct).ConfigureAwait(false);
        var host = request.Host.Host;
        var secure = request.IsHttps;
        return ids.ToDictionary(id => id, Views, StringComparer.Ordinal);

        SubscriptionViews Views(string id)
        {
            var awg = string.Empty;
            foreach (var endpoint in byId[id])
            {
                if (disabledPort.HasValue && ConfigServices.Port(endpoint) == disabledPort)
                {
                    continue;
                }

                var address = SubscriptionAnswer.Address(settings, _panel, secure, host, endpoint, id, _selection);
                if (Uri.TryCreate(address, UriKind.Absolute, out _) && _certificates.Of(address).IsGood)
                {
                    awg = address;
                    break;
                }
            }

            var hasXray = available.Contains(id);
            if (disabledPort.HasValue && awg.Length > 0)
            {
                return OnServices(awg, true, hasXray);
            }

            var xray = hasXray
                ? SubscriptionAnswer.XrayAddress(settings, _panel, secure, host, id, _selection)
                : string.Empty;
            if (disabledPort.HasValue && (_panel.Port == disabledPort
                || !Uri.TryCreate(xray, UriKind.Absolute, out _) || !_certificates.Of(xray).IsGood))
            {
                return SubscriptionViews.Empty;
            }

            var mixed = xray.Length != 0 && byId.Contains(id)
                ? SubscriptionAnswer.XrayAddress(settings, _panel, secure, host, id, _selection, mixed: true)
                : string.Empty;
            return new SubscriptionViews(awg, xray, mixed);
        }
    }

    private IQueryable<AwgEndpoint> Endpoints(string[] ids) =>
        from client in PersonalAwgBindings.Independent(_db)
        join endpoint in _db.Configs on client.ConfigId equals endpoint.Id
        where ids.Contains(client.SubscriptionId) && client.IsEnabled && client.PrivateKey != "" && endpoint.IsEnabled
        orderby endpoint.Id
        select new AwgEndpoint
        {
            SubscriptionId = client.SubscriptionId,
            Endpoint = new ServerConfig
            {
                Name = endpoint.Name,
                Host = endpoint.Host,
                ListenPort = endpoint.ListenPort,
                ServicesPort = endpoint.ServicesPort
            }
        };

    private sealed class AwgEndpoint
    {
        public required string SubscriptionId { get; init; }
        public required ServerConfig Endpoint { get; init; }
    }
}
