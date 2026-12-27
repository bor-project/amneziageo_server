using System.Text.Json;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class XraySettingsRecords
{
    internal async Task StageAsync(
        AppDbContext db,
        XrayCoreEntity core,
        NativeXrayState state,
        CancellationToken ct)
    {
        var initial = core.Revision == 0;
        if (initial)
        {
            var populated = await db.XrayInboundSettings.AnyAsync(ct).ConfigureAwait(false)
                || await db.XrayClientPolicies.AnyAsync(ct).ConfigureAwait(false);
            Check(!populated);
        }
        Check(initial || core.PanelId == state.PanelId);
        core.Configuration = string.Empty;
        core.PanelId = state.PanelId;
        core.NextId = state.NextId;
        core.RoutingEnabled = state.RoutingEnabled;
        var template = state.Template.ToJsonString();
        core.RoutingTemplate = Protect(_routing, template, core.RoutingTemplate);
        core.Revision = checked(core.Revision + 1);
        var interfaces = await StageInboundsAsync(db, state, initial, ct).ConfigureAwait(false);
        await StageClientsAsync(db, state, interfaces, initial, ct).ConfigureAwait(false);
    }

    private async Task<Dictionary<int, Guid>> StageInboundsAsync(
        AppDbContext db,
        NativeXrayState state,
        bool initial,
        CancellationToken ct)
    {
        await db.XrayInterfaces.Where(row => row.PanelId == state.PanelId).LoadAsync(ct).ConfigureAwait(false);
        var bindings = db.XrayInterfaces.Local.Where(row => row.PanelId == state.PanelId)
            .ToDictionary(row => row.Tag, StringComparer.Ordinal);
        var settings = await db.XrayInboundSettings.ToDictionaryAsync(row => row.InterfaceId, ct).ConfigureAwait(false);
        var variants = await db.XrayVariants.ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var ids = new Dictionary<int, Guid>();
        var position = 0;
        foreach (var inbound in state.Inbounds)
        {
            var fields = inbound.Fields;
            if (!bindings.TryGetValue(inbound.Tag, out var binding))
            {
                Check(initial);
                binding = new XrayInterfaceEntity
                {
                    Id = Guid.NewGuid(), PanelId = state.PanelId, Tag = inbound.Tag, Managed = true, CreatedHere = true
                };
                db.XrayInterfaces.Add(binding);
            }
            Check(binding.InboundId == inbound.Id || initial && binding.InboundId is null);
            binding.InboundId = inbound.Id;
            binding.Name = fields.Name;
            binding.PublishedHost = fields.PublishedHost;
            binding.PublishedPort = fields.PublishedPort;
            ids.Add(inbound.Id, binding.Id);
            if (!settings.Remove(binding.Id, out var row))
            {
                row = new XrayInboundSettingsEntity { InterfaceId = binding.Id };
                db.XrayInboundSettings.Add(row);
            }
            row.Position = position++;
            row.Enabled = inbound.Enabled;
            row.Protocol = fields.Protocol;
            row.Transport = fields.Transport;
            row.Security = fields.Security;
            row.Listen = fields.Listen;
            row.Port = fields.Port;
            row.HasVariants = fields.PublishedVariants is not null;
            var options = new InboundOptions(fields.Host, fields.Path, fields.Mode, fields.Target, fields.ServerNames,
                fields.ShortIds, fields.PrivateKey, fields.XhttpSettings, fields.RealitySettings,
                fields.Sniffing, fields.Sockopt, fields.SubSortIndex, fields.ExcludeFromSubscription, fields.Flow);
            var json = JsonSerializer.Serialize(options);
            var scope = binding.Id.ToString("N");
            var protector = _inbounds.CreateProtector(scope);
            row.Options = Protect(protector, json, row.Options);
            var rank = 0;
            foreach (var host in fields.PublishedVariants ?? [])
            {
                if (!variants.Remove(host.Id, out var variant))
                {
                    variant = new XrayVariantEntity { Id = host.Id };
                    db.XrayVariants.Add(variant);
                }
                variant.InterfaceId = binding.Id;
                variant.Position = rank++;
                var data = new VariantOptions(host.Addresses, host.Port, host.Disabled, host.Hidden, host.SortOrder, host.Remark, host.Options);
                var value = JsonSerializer.Serialize(data);
                var purpose = _variants.CreateProtector(scope, host.Id);
                variant.Options = Protect(purpose, value, variant.Options);
            }
        }
        db.XrayVariants.RemoveRange(variants.Values);
        db.XrayInboundSettings.RemoveRange(settings.Values);
        return ids;
    }

    private async Task StageClientsAsync(
        AppDbContext db,
        NativeXrayState state,
        Dictionary<int, Guid> interfaces,
        bool initial,
        CancellationToken ct)
    {
        var panel = state.PanelId;
        await db.XrayClients.Where(row => row.PanelId == panel).LoadAsync(ct).ConfigureAwait(false);
        await db.XrayConfigurations.Where(row => row.Client.PanelId == panel).LoadAsync(ct).ConfigureAwait(false);
        var accounts = db.XrayClients.Local.Where(row => row.PanelId == panel)
            .ToDictionary(row => row.ProviderEmail, StringComparer.OrdinalIgnoreCase);
        var bindings = db.XrayConfigurations.Local.ToDictionary(row => (row.ClientId, row.InterfaceId));
        var policies = await db.XrayClientPolicies.ToDictionaryAsync(row => row.ClientId, ct).ConfigureAwait(false);
        var devices = await db.XrayDevices.ToDictionaryAsync(row => (row.ClientId, row.DeviceHash), ct).ConfigureAwait(false);
        var grants = await db.XrayHostGrants.ToDictionaryAsync(row => (row.ClientId, row.HostId), ct).ConfigureAwait(false);
        var position = 0;
        foreach (var client in state.Clients)
        {
            if (!accounts.TryGetValue(client.Email, out var account))
            {
                Check(initial);
                var id = Guid.NewGuid();
                var scope = id.ToString("N");
                var protector = _clients.CreateProtector(scope);
                var value = client.Credential.ToString("D");
                account = new XrayClientEntity
                {
                    Id = id, PanelId = panel, Name = client.Email, ProviderEmail = client.Email,
                    Credential = protector.Protect(value)
                };
                db.XrayClients.Add(account);
            }
            var credential = Credential(account);
            Check(credential == client.Credential);
            var owner = account.Id;
            foreach (var inbound in client.InboundIds)
            {
                if (!interfaces.TryGetValue(inbound, out var endpoint))
                {
                    throw new XrayFailure("xray-settings");
                }
                var key = (owner, endpoint);
                if (!bindings.Remove(key, out var binding))
                {
                    Check(initial);
                    binding = new XrayConfigurationEntity { Id = Guid.NewGuid(), ClientId = owner, InterfaceId = endpoint };
                    db.XrayConfigurations.Add(binding);
                }
                Check(initial || binding.Ready);
                binding.Ready = true;
            }
            if (!policies.Remove(owner, out var row))
            {
                row = new XrayClientPolicyEntity { ClientId = owner };
                db.XrayClientPolicies.Add(row);
            }
            row.Position = position++;
            ApplyPolicy(row, client);
            var rank = 0;
            foreach (var hash in client.DeviceHashes ?? [])
            {
                var key = (owner, hash);
                if (!devices.Remove(key, out var device))
                {
                    device = new XrayDeviceEntity { ClientId = owner, DeviceHash = hash };
                    db.XrayDevices.Add(device);
                }
                device.Position = rank++;
            }
            rank = 0;
            foreach (var host in client.Policy.HostIds ?? [])
            {
                var key = (owner, host);
                if (!grants.Remove(key, out var grant))
                {
                    grant = new XrayHostGrantEntity { ClientId = owner, HostId = host };
                    db.XrayHostGrants.Add(grant);
                }
                grant.Position = rank++;
                grant.InboundId = client.HostInbounds?.TryGetValue(host, out var assigned) == true ? assigned : null;
            }
        }
        foreach (var unmatched in bindings.Values)
        {
            Check(initial || !unmatched.Ready);
            unmatched.Ready = false;
        }
        db.XrayHostGrants.RemoveRange(grants.Values);
        db.XrayDevices.RemoveRange(devices.Values);
        db.XrayClientPolicies.RemoveRange(policies.Values);
    }

    private static void ApplyPolicy(XrayClientPolicyEntity row, NativeXrayClient client)
    {
        var policy = client.Policy;
        row.Enabled = policy.Enabled;
        row.ExpiryTime = policy.ExpiryTime;
        row.TrafficLimit = policy.TrafficLimit;
        row.IpLimit = policy.IpLimit;
        row.Group = policy.Group;
        row.LimitHwid = policy.LimitHwid;
        row.Upload = client.Upload;
        row.Download = client.Download;
        row.BlockedUntil = client.BlockedUntil;
    }

    private static string Protect(IDataProtector protector, string value, string previous)
    {
        return previous.Length > 0 && protector.Unprotect(previous) == value ? previous : protector.Protect(value);
    }
}
