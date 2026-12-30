using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class XraySettingsRecords
{
    private readonly IDataProtector _inbounds;
    private readonly IDataProtector _variants;
    private readonly IDataProtector _clients;
    private readonly IDataProtector _routing;

    /// <summary>
    /// ctor
    /// </summary>
    public XraySettingsRecords(IDataProtectionProvider protection)
    {
        _inbounds = protection.CreateProtector("AmneziaGeo.Xray.Inbound.v1");
        _variants = protection.CreateProtector("AmneziaGeo.Xray.Variant.v1");
        _clients = protection.CreateProtector("AmneziaGeo.Xray.ClientCredential.v1");
        _routing = protection.CreateProtector("AmneziaGeo.Xray.Routing.v1");
    }

    private sealed record InboundOptions(
        string Host,
        string Path,
        string Mode,
        string Target,
        string[] ServerNames,
        string[] ShortIds,
        string? PrivateKey,
        JsonElement? XhttpSettings,
        JsonElement? RealitySettings,
        JsonElement? Sniffing,
        JsonElement? Sockopt,
        int? SubSortIndex,
        bool? ExcludeFromSubscription,
        string Flow);

    private sealed record VariantOptions(
        string[] Addresses,
        int Port,
        bool Disabled,
        bool Hidden,
        int SortOrder,
        string Remark,
        XrayHostOptions? Options);

    internal async Task<NativeXrayState> ReadAsync(
        AppDbContext db,
        XrayCoreEntity core,
        CancellationToken ct)
    {
        Check(core.Revision > 0 && core.PanelId.Length > 0 && core.NextId > 0 && core.Configuration.Length == 0);
        var routing = _routing.Unprotect(core.RoutingTemplate);
        var state = new NativeXrayState
        {
            PanelId = core.PanelId,
            NextId = core.NextId,
            RoutingEnabled = core.RoutingEnabled,
            Template = JsonNode.Parse(routing) as JsonObject ?? throw new XrayFailure("xray-settings")
        };
        var bindings = await db.XrayInterfaces.AsNoTracking().Where(row => row.PanelId == core.PanelId)
            .ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var variants = await db.XrayVariants.AsNoTracking().OrderBy(row => row.Position).ToListAsync(ct).ConfigureAwait(false);
        var byInterface = variants.ToLookup(row => row.InterfaceId);
        var settings = await db.XrayInboundSettings.AsNoTracking().OrderBy(row => row.Position).ToListAsync(ct).ConfigureAwait(false);
        var ids = new Dictionary<Guid, int>();
        foreach (var row in settings)
        {
            if (!bindings.TryGetValue(row.InterfaceId, out var binding) || binding.InboundId is not { } id)
            {
                throw new XrayFailure("xray-settings");
            }
            ids.Add(binding.Id, id);
            var published = byInterface[binding.Id];
            var fields = ReadFields(row, binding, published, id);
            var inbound = new NativeXrayInbound(id, binding.Tag, fields, row.Enabled);
            state.Inbounds.Add(inbound);
        }

        var accounts = await db.XrayClients.AsNoTracking().Where(row => row.PanelId == core.PanelId)
            .ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var links = await db.XrayConfigurations.AsNoTracking().Where(row => row.Ready && row.Client.PanelId == core.PanelId)
            .Select(row => new { row.ClientId, row.InterfaceId, row.Id, row.Upload, row.Download, row.PreserveProviderEmail })
            .ToListAsync(ct).ConfigureAwait(false);
        var memberships = links.ToLookup(row => row.ClientId);
        var policies = await db.XrayClientPolicies.AsNoTracking().OrderBy(row => row.Position).ToListAsync(ct).ConfigureAwait(false);
        var devices = await db.XrayDevices.AsNoTracking().OrderBy(row => row.Position).ToListAsync(ct).ConfigureAwait(false);
        var grants = await db.XrayHostGrants.AsNoTracking().OrderBy(row => row.Position).ToListAsync(ct).ConfigureAwait(false);
        var allowed = grants.ToLookup(row => row.ClientId);
        var hashes = devices.ToLookup(row => row.ClientId, row => row.DeviceHash);
        foreach (var row in policies)
        {
            if (!accounts.TryGetValue(row.ClientId, out var account))
            {
                throw new XrayFailure("xray-settings");
            }
            var hosts = allowed[row.ClientId].ToArray();
            var linksForClient = memberships[row.ClientId];
            var inboundIds = linksForClient.Select(link => ids.GetValueOrDefault(link.InterfaceId)).Order().ToList();
            var deviceHashes = hashes[row.ClientId].ToArray();
            var client = ReadClient(account, row, inboundIds, hosts, deviceHashes);
            if (account.PersonalDeviceId.HasValue || account.DelegatedDeviceId.HasValue)
            {
                var counters = linksForClient.ToDictionary(link => ids[link.InterfaceId],
                    link => new NativeXrayBinding(link.Id, link.Upload, link.Download)
                    {
                        OriginalEmail = link.PreserveProviderEmail ? account.ProviderEmail : null,
                    });
                client = client with { Bindings = counters };
            }
            state.Clients.Add(client);
        }
        var assigned = policies.Select(policy => policy.ClientId).ToHashSet();
        var complete = links.All(link => assigned.Contains(link.ClientId));
        Check(complete);
        return state;
    }

    internal NativeXrayClient ReadClient(
        XrayClientEntity account,
        XrayClientPolicyEntity row,
        List<int> inboundIds,
        XrayHostGrantEntity[] hosts,
        string[] deviceHashes)
    {
        var linked = !inboundIds.Contains(0) && row.ClientId == account.Id;
        Check(linked);
        var credential = Credential(account);
        var hostIds = hosts.Length == 0 ? null : hosts.Select(host => host.HostId).ToArray();
        var owners = hosts.Where(host => host.InboundId.HasValue)
            .ToDictionary(host => host.HostId, host => host.InboundId!.Value, StringComparer.Ordinal);
        var policy = new XrayClientPolicy(row.Enabled, row.ExpiryTime, row.TrafficLimit, row.IpLimit,
            row.Group, row.LimitHwid, hostIds);
        var known = deviceHashes.Length == 0 ? null : deviceHashes;
        var grantsById = owners.Count == 0 ? null : owners;
        return new NativeXrayClient(account.ProviderEmail, credential, policy, inboundIds,
            row.Upload, row.Download, row.BlockedUntil, known, grantsById);
    }

    internal XrayInterfaceFields ReadFields(
        XrayInboundSettingsEntity row,
        XrayInterfaceEntity binding,
        IEnumerable<XrayVariantEntity> published,
        int inboundId)
    {
        var scope = binding.Id.ToString("N");
        var protection = _inbounds.CreateProtector(scope);
        var options = Read<InboundOptions>(protection, row.Options);
        var variants = published.Select(Variant).ToArray();
        Check(row.HasVariants || variants.Length == 0);
        var hosts = row.HasVariants ? variants : null;
        return new XrayInterfaceFields(binding.Name, row.Listen, row.Port, options.Host, options.Path,
            options.Mode, options.Target, options.ServerNames, options.ShortIds, options.PrivateKey,
            binding.PublishedHost, binding.PublishedPort, options.XhttpSettings, options.RealitySettings,
            options.Sniffing, options.Sockopt, hosts, options.SubSortIndex, options.ExcludeFromSubscription,
            row.Protocol, row.Transport, row.Security, options.Flow);

        XrayHostGroup Variant(XrayVariantEntity item)
        {
            var protector = _variants.CreateProtector(scope, item.Id);
            var value = Read<VariantOptions>(protector, item.Options);
            var ids = new[] { inboundId };
            return new XrayHostGroup(item.Id, ids, value.Addresses, value.Port, value.Disabled, value.Hidden,
                value.SortOrder, value.Remark, value.Options);
        }
    }

    internal Guid Credential(XrayClientEntity account)
    {
        var scope = account.Id.ToString("N");
        var protection = _clients.CreateProtector(scope);
        var value = protection.Unprotect(account.Credential);
        if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty)
        {
            throw new XrayFailure("xray-settings");
        }
        return id;
    }

    private static T Read<T>(IDataProtector protector, string encoded) where T : class
    {
        var json = protector.Unprotect(encoded);
        return JsonSerializer.Deserialize<T>(json) ?? throw new XrayFailure("xray-settings");
    }

    private static void Check(bool valid)
    {
        if (!valid)
        {
            throw new XrayFailure("xray-settings");
        }
    }
}
