using System.Security.Cryptography;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayConfigurationRequest(Guid Id, string? Name, string? SubscriptionId);
internal sealed record XraySubscriptionRequest(string? SubscriptionId);
internal sealed record XrayConfigurationView(Guid Id, string Name, string SubscriptionId, bool Ready, string[] Links);

internal sealed class XrayConfigurationService : IXraySubscriptionSource
{
    private readonly AppDbContext _db;
    private readonly IXrayInterfaceReader _interfaces;
    private readonly IXrayClients _clients;
    private readonly IXrayInventory _inventory;
    private readonly IDataProtector _credentials;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _writes;
    private readonly ILogger<XrayConfigurationService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayConfigurationService(
        AppDbContext db,
        IXrayInterfaceReader interfaces,
        IXrayClients clients,
        IXrayInventory inventory,
        IDataProtectionProvider protection,
        TimeProvider clock,
        XrayInterfaceGate gate,
        ILogger<XrayConfigurationService> logger)
    {
        _db = db;
        _interfaces = interfaces;
        _clients = clients;
        _inventory = inventory;
        _credentials = protection.CreateProtector("AmneziaGeo.Xray.ClientCredential.v1");
        _clock = clock;
        _writes = gate.Writes;
        _logger = logger;
    }

    public async Task<IReadOnlyList<XrayConfigurationView>> ListAsync(Guid interfaceId, CancellationToken ct)
    {
        var binding = await _db.XrayInterfaces.AsNoTracking().SingleOrDefaultAsync(one => one.Id == interfaceId, ct)
            .ConfigureAwait(false) ?? throw new XrayFailure("xray-inbound-missing");
        var rows = await _db.XrayConfigurations.AsNoTracking().Where(one => one.InterfaceId == interfaceId)
            .OrderBy(one => one.Name).ThenBy(one => one.Id).ToListAsync(ct).ConfigureAwait(false);
        var links = rows.Any(one => one.Ready)
            ? await LinksAsync([binding], rows, subscription: false, ct).ConfigureAwait(false)
            : new Dictionary<Guid, string[]>();
        return [.. rows.Select(row => new XrayConfigurationView(row.Id, row.Name, row.SubscriptionId, row.Ready,
            links.GetValueOrDefault(row.Id) ?? []))];
    }

    public async Task<bool> CreateAsync(Guid interfaceId, XrayConfigurationRequest request, CancellationToken ct)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        var id = request.Id;
        if (id == Guid.Empty || name.Length == 0 || name.Length > ClientRules.MaxNameLength || name.Any(char.IsControl))
        {
            throw new XrayFailure("xray-client-request");
        }

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var binding = await _db.XrayInterfaces.FindAsync([interfaceId], ct).ConfigureAwait(false);
            if (binding is not { Managed: true, InboundId: { } inboundId, PendingOperation: null })
            {
                throw new XrayFailure("xray-read-only");
            }

            var configuration = await _db.XrayConfigurations.FindAsync([id], ct).ConfigureAwait(false);
            if (configuration is not null)
            {
                if (configuration.InterfaceId != interfaceId || configuration.Name != name
                    || request.SubscriptionId is not null && request.SubscriptionId != configuration.SubscriptionId)
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
                if (configuration.Ready)
                {
                    return true;
                }
            }

            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            var active = inventory.Inbounds.SingleOrDefault(one => one.Inbound.Id == inboundId);
            if (inventory.PanelId != binding.PanelId || active is not { Editable: true } || active.Inbound.Tag != binding.Tag)
            {
                throw new XrayFailure("xray-identity-conflict");
            }

            var secret = configuration is null ? Guid.NewGuid() : ReadCredential(configuration);
            if (configuration is null)
            {
                var subscriptionId = SubscriptionId(request.SubscriptionId, create: true);
                var protector = _credentials.CreateProtector(id.ToString("N"));
                var protectedKey = protector.Protect(secret.ToString("D"));
                configuration = new XrayConfigurationEntity
                {
                    Id = id, InterfaceId = interfaceId, Name = name, Credential = protectedKey, SubscriptionId = subscriptionId
                };
                _db.XrayConfigurations.Add(configuration);
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            var add = new XrayClientCreate(id, inboundId, binding.Tag, secret, binding.PanelId);
            var response = await _clients.EnsureVlessClientAsync(add, ct).ConfigureAwait(false);
            if (response.State == XrayChangeState.Unknown)
            {
                return false;
            }
            if (response.State != XrayChangeState.Recorded)
            {
                var failure = response.Code ?? "xray-rejected";
                if (failure is "xray-rejected" or "xray-forbidden" or "xray-identity-conflict")
                {
                    _db.XrayConfigurations.Remove(configuration);
                    await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                }
                throw new XrayFailure(failure);
            }

            configuration.Ready = true;
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task RemoveAsync(Guid id, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var configuration = await _db.XrayConfigurations.FindAsync([id], ct).ConfigureAwait(false);
            if (configuration is null)
            {
                return;
            }

            var binding = await _db.XrayInterfaces.FindAsync([configuration.InterfaceId], ct).ConfigureAwait(false);
            if (binding?.InboundId is not { } inboundId)
            {
                throw new XrayFailure("xray-identity-conflict");
            }

            var credential = ReadCredential(configuration);
            var detach = new XrayClientCreate(id, inboundId, binding.Tag, credential, binding.PanelId);
            var result = await _clients.DetachVlessClientAsync(detach, ct).ConfigureAwait(false);
            if (result.State != XrayChangeState.Recorded)
            {
                throw new XrayFailure(result.Code ?? "xray-not-confirmed");
            }

            _db.XrayConfigurations.Remove(configuration);
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task SetSubscriptionAsync(Guid id, XraySubscriptionRequest request, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var config = await _db.XrayConfigurations.FindAsync([id], ct).ConfigureAwait(false);
            if (config?.Ready != true)
            {
                throw new XrayFailure("xray-client-missing");
            }

            config.SubscriptionId = SubscriptionId(request.SubscriptionId, create: false);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct)
    {
        var rows = await _db.XrayConfigurations.AsNoTracking().Where(one => one.Ready && one.SubscriptionId == id)
            .OrderBy(one => one.Name).ThenBy(one => one.Id).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }
        var ids = rows.Select(one => one.InterfaceId).Distinct().ToArray();
        var bindings = await _db.XrayInterfaces.AsNoTracking().Where(one => ids.Contains(one.Id)).ToListAsync(ct).ConfigureAwait(false);
        try
        {
            var links = await LinksAsync(bindings, rows, subscription: true, ct).ConfigureAwait(false);
            var offered = links.Values.SelectMany(one => one).Distinct(StringComparer.Ordinal).ToArray();
            return new XraySubscription(offered);
        }
        catch (XrayFailure)
        {
            return new XraySubscription([], false);
        }
    }

    private async Task<Dictionary<Guid, string[]>> LinksAsync(
        IReadOnlyList<XrayInterfaceEntity> bindings,
        IReadOnlyList<XrayConfigurationEntity> configs,
        bool subscription,
        CancellationToken ct)
    {
        var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
        if (bindings.Any(binding => binding.PanelId != inventory.PanelId))
        {
            throw new XrayFailure("xray-panel-changed");
        }

        var rows = inventory.Inbounds.ToDictionary(row => row.Inbound.Id);
        var parents = bindings.ToDictionary(one => one.Id);
        var sites = await _inventory.ListHostsAsync(ct, inventory.PanelId).ConfigureAwait(false);
        var panelHost = new Uri(inventory.Address).Host;
        var result = new Dictionary<Guid, string[]>();
        foreach (var config in configs.Where(one => one.Ready))
        {
            var binding = parents[config.InterfaceId];
            if (binding.InboundId is not { } id || !rows.TryGetValue(id, out var row)
                || row.Inbound.Tag != binding.Tag || !row.Inbound.Enabled
                || subscription && XuiJson.Flag(row.Data, "excludeFromSubscription"))
            {
                continue;
            }

            var secret = ReadCredential(config);
            if (!HasClient(row, config.Id, secret))
            {
                continue;
            }

            var positions = Locations(binding, row, sites, panelHost);
            var links = new List<string>();
            foreach (var (address, port) in positions)
            {
                var link = XrayConfigLink.Build(row, secret, address, port, config.Name);
                if (link is not null)
                {
                    links.Add(link);
                }
            }
            result.Add(config.Id, [.. links.Distinct(StringComparer.Ordinal)]);
        }

        return result;
    }

    private bool HasClient(XrayInterfaceSnapshot row, Guid id, Guid credential)
    {
        var list = XuiJson.Field(row.Settings, "clients");
        if (list.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return false;
        }

        var email = "ag-" + id.ToString("N");
        foreach (var client in list.EnumerateArray())
        {
            if (!XuiJson.Flag(client, "enable") || XuiJson.String(client, "email") != email
                || !Guid.TryParse(XuiJson.String(client, "id"), out var held) || held != credential)
            {
                continue;
            }
            var expiry = XuiJson.Field(client, "expiryTime");
            var ended = expiry.ValueKind == System.Text.Json.JsonValueKind.Number && expiry.TryGetInt64(out var time)
                && time > 0 && _clock.GetUtcNow().ToUnixTimeMilliseconds() >= time;
            return !ended;
        }
        return false;
    }

    private static IEnumerable<(string Address, int Port)> Locations(
        XrayInterfaceEntity binding, XrayInterfaceSnapshot row, IReadOnlyList<XrayHostGroup> sites, string panelHost)
    {
        var port = binding.PublishedPort ?? row.Inbound.Port;
        if (binding.PublishedHost.Length > 0)
        {
            return [(binding.PublishedHost, port)];
        }

        var selected = sites.Where(site => site.InboundIds.Contains(row.Inbound.Id)).ToArray();
        if (selected.Length == 0)
        {
            return [(panelHost, port)];
        }

        return selected.Where(site => !site.Disabled).SelectMany(site =>
            site.Addresses.Select(address => (address, binding.PublishedPort ?? (site.Port > 0 ? site.Port : row.Inbound.Port))));
    }

    private Guid ReadCredential(XrayConfigurationEntity config)
    {
        try
        {
            var scope = config.Id.ToString("N");
            var protector = _credentials.CreateProtector(scope);
            var secret = protector.Unprotect(config.Credential);
            return Guid.Parse(secret);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            _logger.LogError(ex, "Could not read the Xray configuration credential");
            throw new XrayFailure("xray-operation-unreadable");
        }
    }

    private static string SubscriptionId(string? requested, bool create)
    {
        if (requested is null && create)
        {
            var secret = RandomNumberGenerator.GetBytes(18);
            return Convert.ToHexStringLower(secret);
        }
        var value = requested ?? string.Empty;
        if (value.Length != 0 && !ClientRules.IsSubscription(value))
        {
            throw new XrayFailure("bad-client-subscription");
        }
        return value;
    }
}
