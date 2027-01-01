using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class PersonalXrayFileSource : IPersonalFileSource, IPersonalHappFileSource
{
    private readonly AppDbContext _db;
    private readonly FederationStore _servers;
    private readonly LocalComponents _components;
    private readonly IXrayCoreProcess _core;
    private readonly XrayRouteSignal _routes;
    private readonly XraySettingsRecords _records;
    private readonly TimeProvider _clock;
    private readonly ILogger<PersonalXrayFileSource> _logger;
    private readonly ProfileAdmission? _admission;
    private readonly XrayAdmissionTickets? _tickets;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalXrayFileSource(
        AppDbContext db,
        FederationStore servers,
        LocalComponents components,
        IXrayCoreProcess core,
        XrayRouteSignal routes,
        IDataProtectionProvider protection,
        TimeProvider clock,
        ILogger<PersonalXrayFileSource> logger,
        ProfileAdmission? admission = null,
        XrayAdmissionTickets? tickets = null)
    {
        _db = db;
        _servers = servers;
        _components = components;
        _core = core;
        _routes = routes;
        _records = new XraySettingsRecords(protection);
        _clock = clock;
        _logger = logger;
        _admission = admission;
        _tickets = tickets;
    }

    /// <summary>
    /// Формирует адреса одного входа для разрешённой установки.
    /// </summary>
    public Task<PersonalFile?> ReadAsync(
        PersonalProfileEntity profile,
        string host,
        CancellationToken ct) => _routes.Pending(profile.Id)
            ? Task.FromResult<PersonalFile?>(null)
            : PublishAsync(profile, host, ct);

    public async Task<PersonalFile?> ReadDelegatedAsync(
        DelegatedProfileEntity profile,
        string host,
        CancellationToken ct)
    {
        var granted = await DelegatedBindings.IsGrantedAsync(_db, profile, ct).ConfigureAwait(false);
        return granted ? await PublishAsync(profile, host, ct).ConfigureAwait(false) : null;
    }

    public async Task<HappFile> ReadHappAsync(
        PersonalProfileEntity profile,
        string host,
        string? hardware,
        bool activate,
        CancellationToken ct)
    {
        if (_routes.Pending(profile.Id) || profile.BindingId is not { } binding)
        {
            return new HappFile(null, "access-unavailable");
        }

        var decision = _admission is null ? AdmissionResult.Open
            : await _admission.AdmitAsync("xray", binding, hardware, amneziaGeo: false, connect: activate, ct)
                .ConfigureAwait(false);
        if (decision.Error is not null || decision.AmneziaGeoOnly || decision.BindDevice && decision.Secret is null)
        {
            return new HappFile(null, decision.Error ?? "access-unavailable");
        }

        var file = await PublishAsync(profile, host, ct, decision).ConfigureAwait(false);
        return new HappFile(file, file is null ? "access-unavailable" : null);
    }

    private async Task<PersonalFile?> PublishAsync(
        IProfileBinding profile,
        string host,
        CancellationToken ct,
        AdmissionResult? external = null)
    {
        if (!_components.Roles.Amnezia || !_core.Running || profile.Protocol != AccessProtocol.Xray || profile.DeviceId == Guid.Empty
            || !Guid.TryParseExact(profile.InterfaceId, "D", out var interfaceId) || interfaceId == Guid.Empty
            || !Guid.TryParseExact(profile.BindingId, "D", out var bindingId) || bindingId == Guid.Empty)
        {
            return null;
        }

        var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        if (profile.ServerId != local)
        {
            return null;
        }

        try
        {
            return await _db.AloneAsync(() => ReadBindingAsync(profile, interfaceId, bindingId, host, ct, external), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is XrayFailure or CryptographicException or JsonException or FormatException)
        {
            _logger.LogWarning(ex, "Could not publish the Xray profile");
            return null;
        }
    }

    private async Task<PersonalFile?> ReadBindingAsync(
        IProfileBinding profile,
        Guid interfaceId,
        Guid bindingId,
        string host,
        CancellationToken ct,
        AdmissionResult? external)
    {
        var current = PersonalBindings.Available(_db, profile);
        var personalId = profile is PersonalProfileEntity ? profile.DeviceId : default(Guid?);
        var delegatedId = profile is DelegatedProfileEntity ? profile.DeviceId : default(Guid?);
        var query =
            from config in _db.XrayConfigurations.AsNoTracking()
            join binding in _db.XrayInterfaces on config.InterfaceId equals binding.Id
            join core in _db.XrayCore on binding.PanelId equals core.PanelId
            join settings in _db.XrayInboundSettings on binding.Id equals settings.InterfaceId
            join policy in _db.XrayClientPolicies on config.ClientId equals policy.ClientId
            where config.Id == bindingId && config.Ready && config.InterfaceId == interfaceId
                && config.Client.PersonalDeviceId == personalId && config.Client.DelegatedDeviceId == delegatedId
                && config.Client.PanelId == core.PanelId
                && core.Id == 1 && core.Revision > 0 && binding.Managed && binding.PendingOperation == null
                && settings.Enabled && current.Any()
            select new { config.Client, Binding = binding, Settings = settings, Policy = policy };
        var row = await query.SingleOrDefaultAsync(ct).ConfigureAwait(false);
        if (row is null || row.Binding.InboundId is not > 0)
        {
            return null;
        }

        var inboundId = row.Binding.InboundId.Value;
        var variants = await _db.XrayVariants.AsNoTracking().Where(item => item.InterfaceId == interfaceId)
            .OrderBy(item => item.Position).ToArrayAsync(ct).ConfigureAwait(false);
        var fields = _records.ReadFields(row.Settings, row.Binding, variants, inboundId);
        if (fields.ExcludeFromSubscription == true)
        {
            return null;
        }

        var grants = await _db.XrayHostGrants.AsNoTracking().Where(item => item.ClientId == row.Client.Id)
            .OrderBy(item => item.Position).ToArrayAsync(ct).ConfigureAwait(false);
        var inboundIds = new List<int> { inboundId };
        var hashes = Array.Empty<string>();
        var client = _records.ReadClient(row.Client, row.Policy, inboundIds, grants, hashes);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (!NativeXrayClients.IsActive(client, now))
        {
            return null;
        }

        var inbound = new NativeXrayInbound(inboundId, row.Binding.Tag, fields, true);
        var state = new NativeXrayState
        {
            PanelId = row.Binding.PanelId,
            Inbounds = [inbound],
            Clients = [client],
        };
        var access = NativeXrayAccess.Check(state, client, null, register: false);
        if (access is not { Allowed: true })
        {
            return null;
        }

        var hosts = fields.PublishedVariants ?? [];
        if (access.HostIds is { } allowed)
        {
            hosts = [.. hosts.Where(site => allowed.Contains(site.Id))];
        }
        var snapshot = NativeXrayInbounds.Snapshot(state, inbound);
        var direct = access.HostIds is null;
        var credential = client.Credential;
        if (external is not null && _admission is not null)
        {
            var id = bindingId.ToString("D");
            var currentAccess = await _admission.ReadAsync("xray", id, ct).ConfigureAwait(false);
            if (currentAccess.AmneziaGeoOnly || currentAccess.BindDevice != external.BindDevice
                || currentAccess.Secret != external.Secret || currentAccess.Error is not null)
            {
                return null;
            }

            if (external.Secret is { } secret)
            {
                credential = XrayAdmissionMap.Credential(secret);
            }
        }

        var links = XrayPublication.Build(row.Binding, snapshot, hosts, string.Empty, row.Client.Name,
            credential, subscription: true, allowDirect: direct, local: true);
        if (links.Length == 0 || !_core.Running)
        {
            return null;
        }

        if (_admission is not null && external is null)
        {
            var id = bindingId.ToString("D");
            var permission = await _admission.ReadAsync("xray", id, ct).ConfigureAwait(false);
            if (permission.Restricted)
            {
                if (_tickets is null || profile is not PersonalProfileEntity personal || string.IsNullOrEmpty(host))
                {
                    return null;
                }
                var identity = await _servers.GetSigningIdentityAsync(ct).ConfigureAwait(false);
                var subscription = XrayAdmissionTickets.PersonalScope(personal);
                links = _tickets.Add(links, identity, host, interfaceId, personal.Id, subscription, row.Client.Credential);
            }
        }

        var title = $"{row.Client.Name} · {row.Binding.Name}";
        var body = string.Join('\n', links);
        return new PersonalFile(title, body);
    }
}
