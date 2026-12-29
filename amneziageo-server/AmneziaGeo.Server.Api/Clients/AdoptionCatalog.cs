using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record AdoptionSource(
    AdoptionCandidate Candidate,
    AccessInterface Target,
    string Stamp,
    ClientEntity? Peer = null,
    XrayConfigurationEntity? Link = null,
    int? Inbound = null,
    XrayClientPolicyEntity? Policy = null)
{
    internal AdoptionKey Key => new(Candidate.Protocol, Candidate.Id);
}

internal sealed class AdoptionCatalog
{
    private readonly XraySettingsRecords _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    /// <summary>
    /// ctor
    /// </summary>
    internal AdoptionCatalog(
        IDataProtectionProvider protection,
        TimeProvider clock,
        ILogger logger)
    {
        _settings = new XraySettingsRecords(protection);
        _clock = clock;
        _logger = logger;
    }

    internal async Task<AdoptionSource[]> ReadAsync(
        AppDbContext db,
        IReadOnlyList<PanelInterface> interfaces,
        CancellationToken ct)
    {
        var entries = interfaces.Where(i => i.Local).ToDictionary(i => (i.Protocol, i.InterfaceId));
        var members = PersonalAwgBindings.Independent(db);
        var peers = await members.AsNoTracking().OrderBy(row => row.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var accounts = await PersonalXrayBindings.IndependentClients(db).AsNoTracking()
            .ToArrayAsync(ct).ConfigureAwait(false);
        var ids = accounts.Select(account => account.Id).ToArray();
        var links = await db.XrayConfigurations.AsNoTracking().Include(link => link.Client)
            .Where(link => ids.Contains(link.ClientId)).OrderBy(link => link.Id).ToArrayAsync(ct).ConfigureAwait(false);
        var bindings = await db.XrayInterfaces.AsNoTracking().ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var policies = await db.XrayClientPolicies.AsNoTracking().Where(policy => ids.Contains(policy.ClientId))
            .ToDictionaryAsync(policy => policy.ClientId, ct).ConfigureAwait(false);
        var used = await db.Traffic.AsNoTracking().Select(row => row.ClientId).Distinct()
            .ToHashSetAsync(ct).ConfigureAwait(false);
        var groups = peers.Select(p => p.SubscriptionId).Concat(accounts.Select(a => a.SubscriptionId))
            .Where(id => id.Length > 0).ToLookup(id => id, StringComparer.Ordinal);
        var duplicates = await db.Clients.AsNoTracking().GroupBy(peer => peer.PublicKey)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSetAsync(ct).ConfigureAwait(false);
        var result = new List<AdoptionSource>();
        foreach (var peer in peers)
        {
            var endpoint = ConfigItems.Id(peer.ConfigId);
            if (!entries.TryGetValue(("awg", endpoint), out var item))
            {
                continue;
            }

            var id = ConfigItems.Id(peer.Id);
            var target = item.Target();
            var effect = Effect(peer.SubscriptionId);
            var conflict = effect == "shared" ? "shared"
                : !item.Available || !peer.IsEnabled ? "unavailable"
                : peer.PrivateKey.Length == 0 || peer.PublicKey.Length == 0 || duplicates.Contains(peer.PublicKey)
                    ? "credentials" : null;
            var access = peer.IsEnabled ? "active" : "disabled";
            var history = used.Contains(peer.Id) ? "preserved" : "none";
            var candidate = new AdoptionCandidate("awg", id, id, peer.Name, item.Server, item.Name, endpoint,
                conflict, effect, access, history);
            var snapshot = new { peer.Id, peer.ConfigId, peer.PublicKey, peer.Address, peer.SubscriptionId, peer.UpdatedUtc, peer.ClientSettingsJson };
            var stamp = PanelRevision.Of(snapshot);
            var source = new AdoptionSource(candidate, target, stamp, Peer: peer);
            result.Add(source);
        }

        var inboundSettings = await db.XrayInboundSettings.AsNoTracking()
            .ToDictionaryAsync(row => row.InterfaceId, ct).ConfigureAwait(false);
        var variants = await db.XrayVariants.AsNoTracking().OrderBy(row => row.Position)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var grants = await db.XrayHostGrants.AsNoTracking().Where(row => ids.Contains(row.ClientId))
            .OrderBy(row => row.Position).ToArrayAsync(ct).ConfigureAwait(false);
        var grantsByClient = grants.ToLookup(row => row.ClientId);
        var variantsByInterface = variants.ToLookup(row => row.InterfaceId);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var byClient = links.ToLookup(row => row.ClientId);
        foreach (var link in links)
        {
            var client = link.Client;
            var endpoint = link.InterfaceId.ToString("D");
            var external = !entries.TryGetValue(("xray", endpoint), out var item);
            var binding = bindings.GetValueOrDefault(link.InterfaceId);
            var policy = policies.GetValueOrDefault(client.Id);
            var group = byClient[client.Id];
            var effect = Effect(client.SubscriptionId);
            var conflict = external || binding is not { Managed: true } || binding.PanelId != client.PanelId
                ? "external" : effect == "shared" ? "shared"
                : policy is not { Enabled: true } || !link.Ready || !item!.Available ? "unavailable"
                : policy.LimitHwid > 0 || client.Credential.Length == 0 ? "credentials" : null;
            var permissions = grantsByClient[client.Id].ToArray();
            var allowed = conflict is null && inboundSettings.TryGetValue(link.InterfaceId, out var settings)
                && CanPublish(client, binding!, settings, variantsByInterface[link.InterfaceId], policy!, permissions, now);
            if (!allowed)
            {
                conflict ??= "unavailable";
            }
            var access = allowed ? "active" : "disabled";
            var history = policy is null || policy.Upload == 0 && policy.Download == 0
                && link.Upload == 0 && link.Download == 0 ? "none"
                : group.Count() > 1 && (policy.Upload > group.Sum(row => (decimal)row.Upload)
                    || policy.Download > group.Sum(row => (decimal)row.Download)) ? "aggregate" : "preserved";
            var id = link.Id.ToString("D");
            var owner = client.Id.ToString("D");
            var label = link.DisplayName ?? client.Name;
            var candidate = new AdoptionCandidate("xray", id, owner, label, item?.Server ?? string.Empty,
                item?.Name ?? binding?.Name ?? endpoint, endpoint, conflict, effect, access, history);
            var target = new AccessInterface(item?.ServerId ?? Guid.Empty, AccessProtocol.Xray, endpoint);
            var snapshot = new { client.Id, client.PanelId, client.SubscriptionId, client.Credential,
                client.ProviderEmail, binding?.InboundId, policy?.TrafficLimit, policy?.IpLimit, policy?.ExpiryTime,
                policy?.Group, policy?.LimitHwid, permissions, link.ClientSettingsJson };
            var stamp = PanelRevision.Of(snapshot);
            var source = new AdoptionSource(candidate, target, stamp, Link: link, Inbound: binding?.InboundId, Policy: policy);
            result.Add(source);
        }

        return result.ToArray();

        string Effect(string link) => link.Length == 0 ? "none" : groups[link].Count() > 1 ? "shared" : "replaced";
    }

    private bool CanPublish(
        XrayClientEntity account,
        XrayInterfaceEntity binding,
        XrayInboundSettingsEntity settings,
        IEnumerable<XrayVariantEntity> variants,
        XrayClientPolicyEntity policy,
        XrayHostGrantEntity[] permissions,
        long now)
    {
        if (!settings.Enabled || binding.InboundId is not { } id)
        {
            return false;
        }

        try
        {
            var fields = _settings.ReadFields(settings, binding, variants, id);
            var client = _settings.ReadClient(account, policy, [id], permissions, []);
            if (!NativeXrayClients.IsActive(client, now))
            {
                return false;
            }

            var inbound = new NativeXrayInbound(id, binding.Tag, fields, true);
            var view = new NativeXrayState { Inbounds = [inbound], Clients = [client] };
            var access = NativeXrayAccess.Check(view, client, null, register: false);
            if (access is not { Allowed: true })
            {
                return false;
            }

            var hosts = fields.PublishedVariants ?? [];
            if (access.HostIds is { } granted)
            {
                hosts = [.. hosts.Where(host => granted.Contains(host.Id))];
            }

            var snapshot = NativeXrayInbounds.Snapshot(view, inbound);
            var direct = access.HostIds is null;
            var links = XrayPublication.Build(binding, snapshot, hosts, string.Empty, account.Name,
                client.Credential, subscription: true, allowDirect: direct, local: true);
            return links.Length > 0;
        }
        catch (Exception ex) when (ex is XrayFailure or CryptographicException or JsonException or FormatException)
        {
            _logger.LogWarning(ex, "Could not verify access for Xray configuration on {InterfaceId}", binding.Id);
            return false;
        }
    }
}
