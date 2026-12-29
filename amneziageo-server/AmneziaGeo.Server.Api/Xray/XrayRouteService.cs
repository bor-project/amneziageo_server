using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayRouteChoice(Guid Id, string Name, string Value, Guid[]? InboundIds = null);
internal sealed record XrayRouteChoices(IReadOnlyList<XrayRouteChoice> Inbounds, IReadOnlyList<XrayRouteChoice> Clients);
internal sealed record XrayRoutePreview(
    string Revision,
    bool Enabled,
    bool CanApply,
    bool Local,
    IReadOnlyList<XrayRouteChoice> Inbounds,
    IReadOnlyList<XrayRouteIssue> Issues,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Changed,
    string SyncState);
internal sealed record XrayRouteApply(string? Revision, bool Enabled);
internal sealed record XrayRouteTest(
    string? Target,
    int? Port,
    string? Protocol,
    Guid Inbound,
    Guid? Client,
    int? SourcePort = null);
internal sealed record XrayRouteTestAnswer(
    string Inbound,
    string Verdict,
    string Outbound,
    string[] Balancers,
    string Client,
    string Selected,
    string SyncState,
    RouteTestResponse Forecast);

internal sealed partial class XrayRouteService : IRouteWriteGuard
{
    private readonly AppDbContext _db;
    private readonly IXrayRouting _engine;
    private readonly IXrayInterfaceReader _interfaces;
    private readonly XrayConfigurationService _clients;
    private readonly RouteApplier _routes;
    private readonly XrayDnsAdapter _dns;
    private readonly XrayStandIns? _standIns;
    private readonly SemaphoreSlim _writes;
    private readonly ILogger<XrayRouteService> _logger;
    private readonly XrayRouteSignal _signal;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayRouteService(
        AppDbContext db,
        IXrayRouting engine,
        IXrayInterfaceReader interfaces,
        XrayConfigurationService clients,
        RouteApplier routes,
        XrayDnsAdapter dns,
        XrayInterfaceGate gate,
        XrayRouteSignal signal,
        ILogger<XrayRouteService> logger,
        XrayStandIns? standIns = null)
    {
        _db = db;
        _engine = engine;
        _interfaces = interfaces;
        _clients = clients;
        _routes = routes;
        _dns = dns;
        _standIns = standIns;
        _writes = gate.Writes;
        _signal = signal;
        _logger = logger;
    }

    public async Task<XrayRouteChoices> ChoicesAsync(CancellationToken ct)
    {
        var stored = await _engine.ReadAsync(ct).ConfigureAwait(false);

        var inbounds = await InboundsAsync(stored.PanelId, ct).ConfigureAwait(false);
        var clients = await _db.XrayClients.AsNoTracking().Where(row => row.PanelId == stored.PanelId)
            .OrderBy(row => row.Name).ThenBy(row => row.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var entries = inbounds.Select(row => Choice(row.Id, row.Name)).ToArray();
        var ids = inbounds.Select(row => row.Id).ToArray();
        var bindings = await _db.XrayConfigurations.AsNoTracking()
            .Where(row => row.Ready && ids.Contains(row.InterfaceId)).ToArrayAsync(ct).ConfigureAwait(false);
        var memberships = bindings.ToLookup(row => row.ClientId, row => row.InterfaceId);
        var users = clients.Select(row => Choice(row.Id, row.Name) with { InboundIds = [.. memberships[row.Id]] }).ToArray();
        return new XrayRouteChoices(entries, users);
    }

    public async Task<XrayRoutePreview> PreviewAsync(bool enabled, CancellationToken ct)
    {
        var candidate = await PrepareAsync(enabled, ct).ConfigureAwait(false);
        return candidate.Preview;
    }

    public async Task ApplyAsync(XrayRouteApply request, CancellationToken ct)
    {
        if (request.Revision is not { Length: 64 })
        {
            throw new XrayFailure("xray-routing-revision");
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidate = await PrepareAsync(request.Enabled, ct).ConfigureAwait(false);
            if (request.Revision != candidate.Preview.Revision)
            {
                throw new XrayFailure("xray-routing-revision");
            }
            if (!candidate.Preview.CanApply)
            {
                throw new XrayFailure("xray-routing-incompatible");
            }

            await WriteAsync(candidate, request.Enabled, ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task<bool> FollowAsync(CancellationToken ct)
    {
        var stored = await _engine.ReadAsync(ct).ConfigureAwait(false);
        if (stored is not { RoutingEnabled: true })
        {
            return true;
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            stored = await _engine.ReadAsync(ct).ConfigureAwait(false);
            if (stored is not { RoutingEnabled: true })
            {
                return true;
            }
            var candidate = await PrepareAsync(true, ct).ConfigureAwait(false);
            if (candidate.Preview.Inbounds.Count == 0)
            {
                candidate = await PrepareAsync(false, ct).ConfigureAwait(false);
            }
            if (!candidate.Preview.CanApply)
            {
                return false;
            }
            if (!JsonNode.DeepEquals(candidate.Template.Document, candidate.Change.Template))
            {
                await WriteAsync(candidate, true, ct).ConfigureAwait(false);
            }
            else
            {
                Publish(candidate);
                _signal.FailedRevision = null;
            }
            return true;
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task<XrayRouteTestAnswer> TestAsync(XrayRouteTest request, CancellationToken ct)
    {
        var host = RouteTester.Host(request.Target);
        var isAddress = IPAddress.TryParse(host, out var address);
        if (!isAddress && (host.Length == 0 || RouteRules.Target(host) is not { Kind: GeoRuleKind.Domain }))
        {
            throw new XrayFailure("xray-routing-target");
        }
        var port = RouteTester.Port(request.Port);
        var sourcePort = RouteTester.Port(request.SourcePort);
        var protocol = request.Protocol ?? RouteProtocol.Tcp;
        if (port is null || sourcePort is null || protocol is not (RouteProtocol.Tcp or RouteProtocol.Udp))
        {
            throw new XrayFailure("xray-routing-target");
        }

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var settings = await _engine.ReadAsync(ct).ConfigureAwait(false);
            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            EnsurePanel(settings, inventory.PanelId);
            var active = await ActiveAsync(inventory, ct).ConfigureAwait(false);
            var match = active.SingleOrDefault(item => item.Inbound.Id == request.Inbound)
                ?? throw new XrayFailure("xray-inbound-missing");
            var client = default(XrayRouteUser);
            if (request.Client is { } clientId)
            {
                var clients = await ClientsAsync(inventory.PanelId, [match], ct).ConfigureAwait(false);
                client = clients.SingleOrDefault(item => item.Id == clientId && item.Inbounds.Length > 0)
                    ?? throw new XrayFailure("xray-client-missing");
            }

            var target = isAddress ? address!.ToString() : host.ToLowerInvariant();
            var user = client?.Email ?? string.Empty;
            var query = new XrayRouteQuestion(match.Inbound.Tag, target, isAddress, port.Value, protocol, user, sourcePort.Value);
            var candidate = await BuildAsync(settings, active, true, ct).ConfigureAwait(false);
            var answer = await _engine.TestAsync(inventory.PanelId, query, ct).ConfigureAwait(false);
            var routing = candidate.Change.Template["routing"];
            var strategy = XrayRouteBuilder.Property(routing, "domainStrategy");
            var hasResolver = candidate.Resolver is not null;
            return XrayRouteForecast.Describe(candidate.Plan, match.Inbound, client, query, answer, strategy,
                hasResolver, candidate.Preview.SyncState);
        }
        finally
        {
            _writes.Release();
        }
    }

    private async Task<Candidate> PrepareAsync(bool enabled, CancellationToken ct)
    {
        var template = await _engine.ReadAsync(ct).ConfigureAwait(false);
        var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
        EnsurePanel(template, inventory.PanelId);
        var active = await ActiveAsync(inventory, ct).ConfigureAwait(false);
        return await BuildAsync(template, active, enabled, ct).ConfigureAwait(false);
    }

    private async Task<Candidate> BuildAsync(
        XrayRouteTemplate template,
        ActiveInbound[] active,
        bool enabled,
        CancellationToken ct)
    {
        var inbounds = active.Select(item => item.Inbound).ToArray();
        var clients = await ClientsAsync(template.PanelId, active, ct).ConfigureAwait(false);
        var inboundKeys = inbounds.Select(row => XrayRouteBuilder.Selector(row.Id)).ToArray();
        var clientKeys = clients.Where(row => row.Inbounds.Length > 0)
            .Select(row => XrayRouteBuilder.Selector(row.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var local = true;
        var plan = await _routes.BuildForXrayAsync(inboundKeys, clientKeys, local, ct).ConfigureAwait(false);
        var resolver = enabled && inbounds.Length > 0 && plan.Dns.IsEnabled ? _dns.Endpoint : null;
        var available = resolver is not null && _standIns is not null
            ? await _standIns.ProfilesAsync(_db, inbounds, clients, ct).ConfigureAwait(false)
            : [];
        var profiles = available.Where(profile => XrayStandIns.Supported(plan, profile)).ToArray();
        var change = XrayRouteBuilder.Build(template.Document, plan, inbounds, clients, local, resolver, enabled, profiles);
        var issues = change.Issues.ToList();
        if (resolver is not null)
        {
            foreach (var leg in plan.Legs)
            {
                var matchesNames = leg.Domains.Count > 0 || !leg.Rule.HasTargets
                    && leg.Rule.Protocol == RouteProtocol.Any && leg.Rule.Ports.Count == 0 && leg.Rule.SourcePorts.Count == 0;
                if (leg.IsOnHost && matchesNames && XrayDnsAdapter.IsAmbiguous(leg.Rule, inboundKeys, clientKeys))
                {
                    var issue = new XrayRouteIssue(leg.Rule.Id, "resolver-scope", leg.Rule.Name, Blocking: false);
                    issues.Add(issue);
                }
            }
        }
        if (enabled && active.Any(item => !XrayJson.Flag(item.Snapshot.Sniffing, "enabled"))
            && plan.Legs.Any(leg => leg.IsOnHost && (leg.Domains.Count > 0 || leg.Rule.Protocol == RouteProtocol.BitTorrent)))
        {
            issues.Add(new XrayRouteIssue(null, "sniffing", string.Empty, Blocking: false));
        }
        var entries = inbounds.Select(row => Choice(row.Id, row.Name)).ToArray();
        var canApply = !issues.Any(issue => issue.Blocking);
        var syncState = SyncState(template, change, canApply, enabled);
        var preview = new XrayRoutePreview(
            change.Revision,
            template.RoutingEnabled,
            canApply,
            local,
            entries,
            issues,
            change.Added,
            change.Removed,
            change.Changed,
            syncState);
        var probeInbound = inbounds.FirstOrDefault()?.Tag;
        return new Candidate(template, change, preview, probeInbound, plan, resolver, clientKeys, profiles);
    }

    private async Task<ActiveInbound[]> ActiveAsync(XrayInterfaceInventory inventory, CancellationToken ct)
    {
        var bindings = await InboundsAsync(inventory.PanelId, ct).ConfigureAwait(false);
        var active = inventory.Inbounds.Where(item => item.Inbound.Local && item.Inbound.Enabled
            && item.Inbound.Tag is { Length: > 0 } and not "api").ToArray();
        var verified = bindings.Join(active,
            binding => (binding.InboundId, binding.Tag),
            item => ((int?)item.Inbound.Id, item.Inbound.Tag),
            (binding, item) => new ActiveInbound(new XrayRouteInbound(binding.Id, binding.Name, binding.Tag), item));
        var unique = active.GroupBy(item => item.Inbound.Tag, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        return verified.Where(item => unique.Contains(item.Inbound.Tag)).ToArray();
    }

    private Task<XrayInterfaceEntity[]> InboundsAsync(string panelId, CancellationToken ct) =>
        _db.XrayInterfaces.AsNoTracking().Where(row => row.PanelId == panelId && row.Managed
            && row.InboundId.HasValue && row.PendingOperation == null).OrderBy(row => row.Name)
            .ThenBy(row => row.Id).ToArrayAsync(ct);

    private async Task<XrayRouteUser[]> ClientsAsync(string panelId, ActiveInbound[] active, CancellationToken ct)
    {
        var byId = active.ToDictionary(item => item.Inbound.Id);
        var ids = byId.Keys.ToArray();
        var bindings = await _db.XrayConfigurations.AsNoTracking().Include(row => row.Client)
            .Where(row => row.Ready && ids.Contains(row.InterfaceId) && row.Client.PanelId == panelId)
            .OrderBy(row => row.ClientId).ThenBy(row => row.InterfaceId).ToArrayAsync(ct).ConfigureAwait(false);
        return bindings.GroupBy(row => row.ClientId).Select(group =>
        {
            var client = group.First().Client;
            var verified = group.Where(row => ConfirmClient(client, byId[row.InterfaceId].Snapshot))
                .Select(row => row.InterfaceId).ToArray();
            return new XrayRouteUser(client.Id, client.Name, client.ProviderEmail, verified);
        }).Where(client => client.Inbounds.Length > 0).ToArray();
    }

    private bool ConfirmClient(XrayClientEntity client, XrayInterfaceSnapshot inbound)
    {
        var member = XrayClientState.Member(inbound, client.ProviderEmail);
        if (member.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        try
        {
            return _clients.OwnsMember(client, member);
        }
        catch (XrayFailure ex)
        {
            _logger.LogWarning(ex, "Could not verify an Xray routing client");
            return false;
        }
    }

    private string SyncState(
        XrayRouteTemplate template,
        XrayRouteChange change,
        bool canApply,
        bool enabled)
    {
        if (!template.RoutingEnabled)
        {
            return "disabled";
        }
        if (!enabled)
        {
            return "removal";
        }
        if (!canApply)
        {
            return "incompatible";
        }
        if (JsonNode.DeepEquals(template.Document, change.Template))
        {
            return "applied";
        }
        return _signal.FailedRevision == change.Revision ? "failed" : "pending";
    }

    private async Task WriteAsync(
        Candidate candidate,
        bool enabled,
        CancellationToken ct)
    {
        try
        {
            await _engine.ReplaceAsync(candidate.Template, candidate.Change, enabled, candidate.ProbeInbound, ct)
                .ConfigureAwait(false);
            Publish(candidate);
            _signal.FailedRevision = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _signal.FailedRevision = candidate.Change.Revision;
            _logger.LogWarning(ex, "Could not apply Xray revision {Revision}", candidate.Change.Revision);
            throw;
        }
    }

    private void Publish(Candidate candidate)
    {
        _dns.Publish(candidate.Resolver, candidate.Plan, candidate.ClientKeys);
        _standIns?.Publish(candidate.Plan, candidate.Profiles);
    }

    private static void EnsurePanel(XrayRouteTemplate settings, string panelId)
    {
        if (panelId != settings.PanelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }
    }

    private static XrayRouteChoice Choice(Guid id, string name)
    {
        var selector = XrayRouteBuilder.Selector(id);
        return new XrayRouteChoice(id, name, selector);
    }

    private sealed record ActiveInbound(XrayRouteInbound Inbound, XrayInterfaceSnapshot Snapshot);
    private sealed record Candidate(
        XrayRouteTemplate Template,
        XrayRouteChange Change,
        XrayRoutePreview Preview,
        string? ProbeInbound,
        RoutePlan Plan,
        string? Resolver,
        IReadOnlySet<string> ClientKeys,
        IReadOnlyList<XrayStandInProfile> Profiles);
}
