using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Dns;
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
    IReadOnlyList<string> Changed);
internal sealed record XrayRouteApply(string? Revision, bool Enabled);
internal sealed record XrayRouteTest(string? Target, int? Port, string? Protocol, Guid Inbound, Guid? Client);
internal sealed record XrayRouteTestAnswer(string Inbound, string Verdict, string Outbound, string[] Balancers);

internal sealed class XrayRouteService
{
    private readonly AppDbContext _db;
    private readonly XuiSettings _settings;
    private readonly XuiConnection _connection;
    private readonly IXrayRouting _engine;
    private readonly IXrayInterfaceReader _interfaces;
    private readonly XrayConfigurationService _clients;
    private readonly RouteApplier _routes;
    private readonly DnsState _dns;
    private readonly SemaphoreSlim _writes;
    private readonly ILogger<XrayRouteService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayRouteService(
        AppDbContext db,
        XuiSettings settings,
        XuiConnection connection,
        IXrayRouting engine,
        IXrayInterfaceReader interfaces,
        XrayConfigurationService clients,
        RouteApplier routes,
        DnsState dns,
        XrayInterfaceGate gate,
        ILogger<XrayRouteService> logger)
    {
        _db = db;
        _settings = settings;
        _connection = connection;
        _engine = engine;
        _interfaces = interfaces;
        _clients = clients;
        _routes = routes;
        _dns = dns;
        _writes = gate.Writes;
        _logger = logger;
    }

    public async Task<XrayRouteChoices> ChoicesAsync(CancellationToken ct)
    {
        var stored = await _settings.ReadAsync(ct).ConfigureAwait(false);
        if (stored is null)
        {
            return new XrayRouteChoices([], []);
        }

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

            await WriteAsync(candidate, ct).ConfigureAwait(false);
            using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _connection.SetRoutingAsync(candidate.Template.PanelId, request.Enabled, finish.Token).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task FollowAsync(CancellationToken ct)
    {
        var stored = await _settings.ReadAsync(ct).ConfigureAwait(false);
        if (stored is not { RoutingEnabled: true })
        {
            return;
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            stored = await _settings.ReadAsync(ct).ConfigureAwait(false);
            if (stored is not { RoutingEnabled: true })
            {
                return;
            }
            var candidate = await PrepareAsync(true, ct).ConfigureAwait(false);
            if (candidate.Preview.Inbounds.Count == 0)
            {
                candidate = await PrepareAsync(false, ct).ConfigureAwait(false);
            }
            if (candidate.Preview.CanApply && !JsonNode.DeepEquals(candidate.Template.Document, candidate.Change.Template))
            {
                await WriteAsync(candidate, ct).ConfigureAwait(false);
            }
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
        var protocol = request.Protocol ?? RouteProtocol.Tcp;
        if (port is null || protocol is not (RouteProtocol.Tcp or RouteProtocol.Udp))
        {
            throw new XrayFailure("xray-routing-target");
        }
        var settings = await _settings.ReadAsync(ct).ConfigureAwait(false) ?? throw new XrayFailure("xray-not-configured");
        var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
        EnsurePanel(settings, inventory.PanelId);
        var active = await ActiveAsync(inventory, ct).ConfigureAwait(false);
        var match = active.SingleOrDefault(item => item.Inbound.Id == request.Inbound)
            ?? throw new XrayFailure("xray-inbound-missing");
        var user = string.Empty;
        if (request.Client is { } clientId)
        {
            var clients = await ClientsAsync(inventory.PanelId, [match], ct).ConfigureAwait(false);
            var client = clients.SingleOrDefault(item => item.Id == clientId && item.Inbounds.Length > 0)
                ?? throw new XrayFailure("xray-client-missing");
            user = client.Email;
        }

        var target = isAddress ? address!.ToString() : host;
        var query = new XrayRouteQuestion(match.Inbound.Tag, target, isAddress, port.Value, protocol, user);
        var answer = await _engine.TestAsync(inventory.PanelId, query, ct).ConfigureAwait(false);
        var verdict = answer.Outbound switch
        {
            XrayRouteBuilder.Block => RouteProbe.Block,
            XrayRouteBuilder.Held => RouteProbe.Held,
            XrayRouteBuilder.Dns => RouteProbe.Resolver,
            XrayRouteBuilder.Direct => RouteProbe.Host,
            _ => answer.Matched ? RouteProbe.Out : "default",
        };
        return new XrayRouteTestAnswer(match.Inbound.Name, verdict, answer.Outbound, answer.Balancers);
    }

    private async Task<Candidate> PrepareAsync(bool enabled, CancellationToken ct)
    {
        var settings = await _settings.ReadAsync(ct).ConfigureAwait(false) ?? throw new XrayFailure("xray-not-configured");
        var template = await _engine.ReadAsync(ct).ConfigureAwait(false);
        EnsurePanel(settings, template.PanelId);
        var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
        EnsurePanel(settings, inventory.PanelId);
        var active = await ActiveAsync(inventory, ct).ConfigureAwait(false);
        var inbounds = active.Select(item => item.Inbound).ToArray();
        var clients = await ClientsAsync(inventory.PanelId, active, ct).ConfigureAwait(false);
        var inboundKeys = inbounds.Select(row => XrayRouteBuilder.Selector(row.Id)).ToArray();
        var clientKeys = clients.Where(row => row.Inbounds.Length > 0)
            .Select(row => XrayRouteBuilder.Selector(row.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var local = template.SharedNetwork && settings.SharedNetwork;
        var plan = await _routes.BuildForXrayAsync(inboundKeys, clientKeys, local, ct).ConfigureAwait(false);
        var resolver = local ? Resolver() : null;
        var change = XrayRouteBuilder.Build(template.Document, plan, inbounds, clients, local, resolver, enabled);
        var issues = change.Issues.ToList();
        if (enabled && template.SharedRules)
        {
            issues.Add(new XrayRouteIssue(null, "shared-priority", string.Empty, Blocking: false));
        }
        if (enabled && active.Any(item => !XuiJson.Flag(item.Snapshot.Sniffing, "enabled"))
            && plan.Legs.Any(leg => leg.IsOnHost && (leg.Domains.Count > 0 || leg.Rule.Protocol == RouteProtocol.BitTorrent)))
        {
            issues.Add(new XrayRouteIssue(null, "sniffing", string.Empty, Blocking: false));
        }
        var entries = inbounds.Select(row => Choice(row.Id, row.Name)).ToArray();
        var canApply = !issues.Any(issue => issue.Blocking);
        var preview = new XrayRoutePreview(
            change.Revision,
            settings.RoutingEnabled,
            canApply,
            local,
            entries,
            issues,
            change.Added,
            change.Removed,
            change.Changed);
        return new Candidate(template, change, preview, inbounds.FirstOrDefault()?.Tag);
    }

    private string? Resolver()
    {
        if (!_dns.IsRunning || _dns.Settings is not { IsEnabled: true } settings)
        {
            return null;
        }
        var local = _dns.Listening.Select(text => IPAddress.TryParse(text, out var address) ? address : null)
            .OfType<IPAddress>().Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
            .OrderByDescending(IPAddress.IsLoopback).FirstOrDefault();
        if (local is null)
        {
            return null;
        }
        var endpoint = new IPEndPoint(local, settings.Port);
        return endpoint.ToString();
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

    private Task WriteAsync(Candidate candidate, CancellationToken ct) =>
        _engine.ReplaceAsync(candidate.Template, candidate.Change, candidate.ProbeInbound, ct);

    private static void EnsurePanel(XuiStored settings, string panelId)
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
        string? ProbeInbound);
}
