using System.Net;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Route;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayStandInProfile(
    Guid Id,
    long Template,
    Guid Client,
    Guid Interface,
    string Tag,
    string Email,
    DomainMatcher Names);

/// <summary>
/// Maintains scoped DNS mappings for active Xray configurations.
/// </summary>
internal sealed class XrayStandIns : IDisposable
{
    internal const string Marker = XrayRouteBuilder.Prefix + "stand-";
    internal const string Range = "198.19.128.0/17";
    internal const string Resolver = "198.18.255.254";

    private readonly StandInBook _book;
    private readonly XrayDnsAdapter _dns;
    private readonly DnsStandIns _addresses;
    private readonly IXrayCoreProcess _core;
    private readonly IConfiguration _configuration;
    private readonly SubscriptionChanges? _changes;
    private readonly IDisposable _configurationChanged;
    private readonly Lock _sync = new();
    private volatile Dictionary<Guid, Entry> _active = [];

    /// <summary>
    /// ctor
    /// </summary>
    public XrayStandIns(
        StandInBook book,
        XrayDnsAdapter dns,
        IXrayCoreProcess core,
        IConfiguration configuration,
        TimeProvider time,
        XrayRouteSignal signal,
        SubscriptionChanges? changes = null)
    {
        _book = book;
        _dns = dns;
        _core = core;
        _configuration = configuration;
        _addresses = new DnsStandIns(time, Range);
        _changes = changes;
        _configurationChanged = ChangeToken.OnChange(configuration.GetReloadToken, signal.Changed);
    }

    internal static JsonArray Destinations() => new(Range, Resolver + "/32");

    internal bool Available(Guid configurationId, long templateId)
    {
        var matcher = _book.ForTemplate(templateId);
        if (matcher is null || !_core.Running)
        {
            return false;
        }
        return _active.TryGetValue(configurationId, out var current)
            && current.Profile.Template == templateId && ReferenceEquals(current.Profile.Names, matcher);
    }

    internal async Task<XrayStandInProfile[]> ProfilesAsync(
        AppDbContext db,
        IReadOnlyList<XrayRouteInbound> inbounds,
        IReadOnlyList<XrayRouteUser> clients,
        CancellationToken ct)
    {
        if (!_book.Holds || clients.Count == 0)
        {
            return [];
        }

        var accounts = clients.ToDictionary(row => row.Id);
        var entrances = inbounds.ToDictionary(row => row.Id);
        var targets = entrances.Keys.ToArray();
        var rows = await db.XrayConfigurations.AsNoTracking()
            .Where(item => item.Ready && targets.Contains(item.InterfaceId) && item.Client.DelegatedDeviceId == null)
            .Select(item => new { item.Id, item.InterfaceId, item.ClientId, item.Client.PersonalDeviceId, item.PreserveProviderEmail })
            .OrderBy(item => item.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var enabled = from profile in db.PersonalProfiles
                      join device in db.PersonalDevices on profile.DeviceId equals device.Id
                      join owner in db.PersonalOwners on device.OwnerId equals owner.Id
                      where !device.Revoked && device.Allowed && device.InstallationHash != null && owner.Enabled
                          && profile.Protocol == AccessProtocol.Xray && profile.Allowed && profile.Provisioned
                          && profile.BindingId != null && !profile.Retiring && profile.PendingAction == AssignmentAction.Keep
                      select new { device.Id, profile.BindingId, owner.TemplateId };
        var devices = await enabled.ToDictionaryAsync(
            profile => (profile.Id, profile.BindingId!), profile => profile.TemplateId ?? 0, ct).ConfigureAwait(false);
        var result = new List<XrayStandInProfile>();
        foreach (var row in rows)
        {
            if (!accounts.TryGetValue(row.ClientId, out var account) || !account.Inbounds.Contains(row.InterfaceId))
            {
                continue;
            }

            var binding = row.Id.ToString("D");
            var template = row.PersonalDeviceId is { } device
                ? devices.GetValueOrDefault((device, binding), -1)
                : XrayProfileTemplate.TemplateId(_configuration, row.Id) ?? -1;
            if (template < 0 || _book.ForTemplate(template) is not { } names)
            {
                continue;
            }

            var tag = entrances[row.InterfaceId].Tag;
            var email = row.PersonalDeviceId is null || row.PreserveProviderEmail
                ? account.Email
                : NativeXrayBinding.EmailFor(row.Id);
            var profile = new XrayStandInProfile(row.Id, template, row.ClientId, row.InterfaceId, tag, email, names);
            result.Add(profile);
        }

        return [.. result];
    }

    internal static bool Supported(RoutePlan plan, XrayStandInProfile profile)
    {
        if (!plan.Dns.IsEnabled)
        {
            return false;
        }
        var inbound = XrayRouteBuilder.Selector(profile.Interface);
        var client = XrayRouteBuilder.Selector(profile.Client);
        return !plan.Legs.Any(leg => leg.Rule.IsEnabled
            && (leg.Rule.SourcePorts.Count > 0 || leg.Rule.Protocol == RouteProtocol.BitTorrent
                && (leg.Rule.HasTargets || leg.Rule.Action != RouteAction.Block))
            && (leg.Rule.Inbounds.Count == 0 || leg.Rule.Inbounds.Contains(inbound, StringComparer.OrdinalIgnoreCase))
            && (leg.Rule.Clients.Count == 0 || leg.Rule.Clients.Contains(client, StringComparer.OrdinalIgnoreCase)));
    }

    internal void Publish(RoutePlan plan, IReadOnlyList<XrayStandInProfile> profiles)
    {
        lock (_sync)
        {
            var next = new Dictionary<Guid, Entry>();
            var changed = _active.Count != profiles.Count;
            foreach (var profile in profiles)
            {
                if (_active.TryGetValue(profile.Id, out var entry) && entry.Profile == profile
                    && !entry.Session.Plan.Dns.Differs(plan.Dns))
                {
                    entry.Session.Plan = XrayDnsAdapter.ProjectProfile(plan, profile);
                    next.Add(profile.Id, entry);
                    continue;
                }

                var scope = Guid.NewGuid().ToString("N") + ":";
                var session = _dns.ForProfile(plan, profile, _addresses, scope);
                var added = new Entry(profile, scope, session);
                next.Add(profile.Id, added);
                changed = true;
            }

            var previous = _active;
            _active = next;
            foreach (var (id, entry) in previous)
            {
                var current = next.GetValueOrDefault(id);
                if (!ReferenceEquals(current, entry))
                {
                    entry.Session.Dispose();
                }
            }
            if (changed)
            {
                _changes?.Published();
            }
        }
    }

    internal async Task<byte[]?> AnswerAsync(
        Guid id,
        ReadOnlyMemory<byte> packet,
        bool tcp,
        CancellationToken ct)
    {
        if (!_active.TryGetValue(id, out var entry))
        {
            return null;
        }
        var response = await entry.Session.Resolver.AnswerAsync(packet, tcp, IPAddress.Loopback, ct)
            .ConfigureAwait(false);
        var current = _active.GetValueOrDefault(id);
        return ReferenceEquals(entry, current) ? response : null;
    }

    internal XrayRouteQuestion? Destination(
        Guid id,
        IPAddress address,
        int port,
        bool tcp)
    {
        if (!_active.TryGetValue(id, out var entry)
            || _addresses.Find(address, entry.Scope) is not { Real: { } real } target
            || Reserved.Contains(real) || real.Equals(ResolverAddress))
        {
            return null;
        }
        var profile = entry.Profile;
        var host = real.ToString();
        var network = tcp ? "tcp" : "udp";
        return new XrayRouteQuestion(profile.Tag, host, true, port, network, profile.Email)
        {
            Domain = target.Name,
        };
    }

    internal static readonly IPAddress ResolverAddress = IPAddress.Parse(Resolver);
    private static readonly IPNetwork Reserved = IPNetwork.Parse(Range);

    public void Dispose()
    {
        _configurationChanged.Dispose();
        lock (_sync)
        {
            var previous = _active;
            _active = [];
            foreach (var entry in previous.Values)
            {
                entry.Session.Dispose();
            }
        }
    }

    private sealed record Entry(XrayStandInProfile Profile, string Scope, XrayDnsAdapter.Session Session);
}
