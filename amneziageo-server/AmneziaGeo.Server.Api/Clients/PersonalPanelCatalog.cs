using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class PersonalPanelCatalog
{
    private readonly AppDbContext _db;
    private readonly FederationStore _servers;
    private readonly LocalComponents _components;
    private readonly PanelStore _panel;
    private readonly XraySettingsRecords _settings;
    private readonly ILogger<PersonalPanelCatalog> _logger;
    private readonly DelegationCatalog? _remote;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalPanelCatalog(
        AppDbContext db,
        FederationStore servers,
        LocalComponents components,
        PanelStore panel,
        IDataProtectionProvider protection,
        ILogger<PersonalPanelCatalog> logger,
        DelegationCatalog? remote = null)
    {
        _db = db;
        _servers = servers;
        _components = components;
        _panel = panel;
        _settings = new XraySettingsRecords(protection);
        _logger = logger;
        _remote = remote;
    }

    /// <summary>
    /// Собирает локальные входы и состояние узлов назначений.
    /// </summary>
    internal async Task<PanelCatalog> ReadAsync(CancellationToken ct)
    {
        var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        var targets = _db.PersonalTemplateTargets.Select(row => row.ServerId);
        var exceptions = _db.PersonalOverrides.Select(row => row.ServerId);
        var profiles = _db.PersonalProfiles.Select(row => row.ServerId);
        var offline = await targets.Union(exceptions).Union(profiles)
            .Where(id => id != local && id != Guid.Empty).ToHashSetAsync(ct).ConfigureAwait(false);
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(offline, active);
        if (!_components.Roles.Amnezia)
        {
            offline.Add(local);
            return new PanelCatalog(local, [], signals);
        }

        var entries = await ReadLocalAsync(local, ct).ConfigureAwait(false);
        if (_remote is not null)
        {
            var peers = await _servers.ListExchangeAsync(ct).ConfigureAwait(false);
            foreach (var peer in peers)
            {
                _remote.Append(peer, entries, offline);
            }
        }

        return new PanelCatalog(local, entries, signals);
    }

    internal async Task<List<PanelInterface>> ReadLocalAsync(Guid local, CancellationToken ct)
    {
        if (!_components.Roles.Amnezia)
        {
            return [];
        }

        var interfaces = new List<PanelInterface>();
        await ReadAwgAsync(local, interfaces, ct).ConfigureAwait(false);
        await ReadXrayAsync(local, interfaces, ct).ConfigureAwait(false);
        var settings = await _panel.ReadAsync(ct).ConfigureAwait(false);
        var server = settings.Domains.FirstOrDefault()
            ?? interfaces.FirstOrDefault(item => item.Available && item.Server.Length > 0)?.Server
            ?? local.ToString("N")[..8];
        return interfaces.Select(item => item with { Server = server }).ToList();
    }

    private async Task ReadAwgAsync(
        Guid local,
        List<PanelInterface> interfaces,
        CancellationToken ct)
    {
        var rows = await _db.Configs.AsNoTracking().Where(row => row.Id > 0)
            .OrderBy(row => row.Name).ThenBy(row => row.Id)
            .Select(row => new { row.Id, row.Name, row.Host, row.ListenPort, row.PublicKey, row.IsEnabled })
            .ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var id = row.Id.ToString(CultureInfo.InvariantCulture);
            var transport = $"UDP · {row.ListenPort}";
            var available = row.IsEnabled && row.ListenPort is > 0 and <= 65535
                && FederationReplicaFeeds.EligibleHost(row.Host) && Curve25519.IsKey(row.PublicKey);
            var entry = new PanelInterface(local, row.Host, "awg", id, row.Name, transport, available, true);
            interfaces.Add(entry);
        }
    }

    private async Task ReadXrayAsync(
        Guid local,
        List<PanelInterface> interfaces,
        CancellationToken ct)
    {
        var query =
            from binding in _db.XrayInterfaces.AsNoTracking()
            join core in _db.XrayCore on binding.PanelId equals core.PanelId
            join settings in _db.XrayInboundSettings on binding.Id equals settings.InterfaceId
            where core.Id == 1 && core.Revision > 0 && binding.Managed && binding.PendingOperation == null
                && binding.Id != Guid.Empty && binding.InboundId > 0
            orderby settings.Position, binding.Id
            select new { Binding = binding, Settings = settings };
        var rows = await query.ToArrayAsync(ct).ConfigureAwait(false);
        var noVariants = Array.Empty<XrayVariantEntity>();
        foreach (var row in rows)
        {
            var binding = row.Binding;
            var inbound = binding.InboundId.GetValueOrDefault();
            try
            {
                var fields = _settings.ReadFields(row.Settings, binding, noVariants, inbound);
                if (fields.ExcludeFromSubscription == true)
                {
                    continue;
                }

                XrayInterfaceBuilder.ValidateProtocol(fields);
                var id = binding.Id.ToString("D");
                var protocol = fields.Protocol switch
                {
                    "vmess" => "VMess",
                    "trojan" => "Trojan",
                    _ => fields.Protocol.ToUpperInvariant(),
                };
                var network = fields.Flow == "xtls-rprx-vision" ? "TCP Vision" : fields.Transport.ToUpperInvariant();
                var port = fields.PublishedPort ?? fields.Port;
                var transport = $"{protocol} · {network} · {port}";
                var name = string.IsNullOrWhiteSpace(binding.Name) ? binding.Tag : binding.Name;
                var available = row.Settings.Enabled && fields.PrivateKey is { Length: 43 }
                    && XrayConfigLink.ValidPublication(fields.PublishedHost, port);
                var entry = new PanelInterface(local, fields.PublishedHost, "xray", id, name, transport, available, true);
                interfaces.Add(entry);
            }
            catch (Exception ex) when (ex is XrayFailure or CryptographicException or JsonException or FormatException)
            {
                _logger.LogWarning(ex, "Could not read the Xray interface for the personal catalog");
            }
        }
    }
}
