using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayConfigurationName(string Name, string PreviousName);
internal sealed record XrayConfigurationRequest(Guid Id, string? Name, string? SubscriptionId, Guid? ClientId = null);
internal sealed record XraySubscriptionRequest(string? SubscriptionId);
internal sealed record XrayImportRequest(Guid InterfaceId, string Email);
internal sealed record XrayConfigurationView(
    Guid Id, Guid ClientId, Guid InterfaceId, string InterfaceName, string Name, string SubscriptionId, bool Ready, string[] Links);
internal sealed record XrayClientSummary(Guid Id, string Name);
internal sealed record XrayClientHost(string Id, string Name);
internal sealed record XrayClientView(
    Guid Id,
    string Name,
    string SubscriptionId,
    string Status,
    string? Problem,
    XrayClientPolicy? Policy,
    XrayClientTraffic? Traffic,
    IReadOnlyList<XrayConfigurationView> Configurations,
    IReadOnlyList<XrayClientHost> AvailableHosts);

internal sealed class XrayConfigurationService : IXraySubscriptionSource
{
    private readonly AppDbContext _db;
    private readonly FederationStore _identity;
    private readonly IXrayInterfaceReader _interfaces;
    private readonly IXrayClients _clients;
    private readonly IXrayClientPolicyWriter _policies;
    private readonly IXrayInventory _inventory;
    private readonly IXraySubscriptionPolicy _subscriptions;
    private readonly IDataProtector _credentials;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _writes;
    private readonly ILogger<XrayConfigurationService> _logger;
    private readonly ProfileAdmission? _admission;
    private readonly XrayAdmissionTickets? _tickets;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayConfigurationService(
        AppDbContext db,
        IXrayInterfaceReader interfaces,
        IXrayClients clients,
        IXrayClientPolicyWriter policies,
        IXrayInventory inventory,
        IXraySubscriptionPolicy subscriptions,
        IDataProtectionProvider protection,
        TimeProvider clock,
        XrayInterfaceGate gate,
        ILogger<XrayConfigurationService> logger,
        FederationStore? identity = null,
        ProfileAdmission? admission = null,
        XrayAdmissionTickets? tickets = null)
    {
        _db = db;
        _identity = identity ?? new FederationStore(db, clock);
        _admission = admission;
        _tickets = tickets;
        _interfaces = interfaces;
        _clients = clients;
        _policies = policies;
        _inventory = inventory;
        _subscriptions = subscriptions;
        _credentials = protection.CreateProtector("AmneziaGeo.Xray.ClientCredential.v1");
        _clock = clock;
        _writes = gate.Writes;
        _logger = logger;
    }

    public async Task<IReadOnlyList<XrayClientSummary>> ListClientsAsync(CancellationToken ct)
    {
        return await PersonalXrayBindings.IndependentClients(_db).AsNoTracking()
            .OrderBy(one => one.Name).ThenBy(one => one.Id)
            .Select(one => new XrayClientSummary(one.Id, one.Name)).ToListAsync(ct).ConfigureAwait(false);
    }

    internal bool OwnsMember(XrayClientEntity client, JsonElement member)
    {
        var credential = ReadCredential(client);
        return HasCredential(member, credential);
    }

    internal Task<PanelFault?> RenameAsync(
        Guid id,
        XrayConfigurationName draft,
        CancellationToken ct) => _db.AloneAsync<PanelFault?>(async () =>
        {
            var name = draft.Name?.Trim();
            if (name is null || !ValidName(name) || draft.Name!.Any(char.IsControl))
            {
                return PanelFault.Invalid();
            }

            var configurations = PersonalXrayBindings.IndependentConfigurations(_db);
            var row = await configurations.Include(c => c.Client)
                .SingleOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false);
            if (row is null)
            {
                return PanelFault.Missing();
            }

            var previous = row.DisplayName ?? row.Client.Name;
            if (previous != draft.PreviousName)
            {
                return PanelFault.Changed();
            }

            if (previous == name)
            {
                return null;
            }

            var siblings = await configurations.Where(c => c.ClientId == row.ClientId && c.Id != id)
                .Select(c => c.DisplayName ?? c.Client.Name).ToArrayAsync(ct).ConfigureAwait(false);
            if (siblings.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return PanelFault.Duplicate();
            }

            row.DisplayName = name;
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return null;
        }, ct);

    public async Task<IReadOnlyList<XrayConfigurationView>> ListAsync(Guid interfaceId, CancellationToken ct)
    {
        var binding = await _db.XrayInterfaces.AsNoTracking().SingleOrDefaultAsync(one => one.Id == interfaceId, ct)
            .ConfigureAwait(false) ?? throw new XrayFailure("xray-inbound-missing");
        var rows = await PersonalXrayBindings.IndependentConfigurations(_db).AsNoTracking().Include(one => one.Client)
            .Where(one => one.InterfaceId == interfaceId)
            .OrderBy(one => one.Client.Name).ThenBy(one => one.Id)
            .ToListAsync(ct).ConfigureAwait(false);
        var current = await _interfaces.IsCurrentAsync(binding.PanelId, ct).ConfigureAwait(false);
        IReadOnlyList<XraySubscriptionMember> links = [];
        if (current && rows.Any(one => one.Ready))
        {
            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            links = await LinksAsync(inventory, [binding], rows, subscription: false, ct).ConfigureAwait(false);
        }
        var byId = links.ToDictionary(item => item.Id, item => item.Links.ToArray());
        return [.. rows.Select(row => Configuration(row, binding.Name, byId, current))];
    }

    public async Task<XrayClientView> ReadClientAsync(Guid id, CancellationToken ct)
    {
        var client = await PersonalXrayBindings.IndependentClients(_db).AsNoTracking()
            .SingleOrDefaultAsync(one => one.Id == id, ct).ConfigureAwait(false)
            ?? throw new XrayFailure("xray-client-missing");
        var configurations = await ClientConfigurationsAsync(id, ct).ConfigureAwait(false);
        var bindings = await BindingsAsync(configurations, ct).ConfigureAwait(false);
        var parents = bindings.ToDictionary(one => one.Id);

        try
        {
            await CheckClientAsync(client, ct).ConfigureAwait(false);
            if (configurations.Count == 0)
            {
                return View("detached");
            }
            if (!configurations.Any(one => one.Ready))
            {
                return View("pending");
            }

            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            CheckPanel(client.PanelId, inventory);
            var secret = ReadCredential(client);
            var member = inventory.Inbounds.Where(row => row.Inbound.Local && XrayInterfaceBuilder.SupportsProtocol(row.Inbound.Protocol))
                .Select(row => XrayClientState.Member(row, client.ProviderEmail))
                .FirstOrDefault(candidate => HasCredential(candidate, secret));
            if (member.ValueKind == JsonValueKind.Undefined)
            {
                return View("missing");
            }

            var policy = XrayClientState.Policy(member);
            var traffic = XrayClientState.Traffic(inventory.Inbounds, client.ProviderEmail);
            var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
            var state = XrayClientState.Status(policy, traffic, now);
            var profiles = await LinksAsync(inventory, bindings, configurations, subscription: false, ct).ConfigureAwait(false);
            var links = profiles.ToDictionary(item => item.Id, item => item.Links.ToArray());
            var hosts = AvailableHosts(inventory, bindings);
            return View(state, policy, traffic, links, hosts);
        }
        catch (XrayFailure ex)
        {
            _logger.LogDebug(ex, "Could not read the Xray client");
            return View("unavailable", problem: ex.Code);
        }

        XrayClientView View(
            string status,
            XrayClientPolicy? policy = null,
            XrayClientTraffic? traffic = null,
            Dictionary<Guid, string[]>? links = null,
            IReadOnlyList<XrayClientHost>? hosts = null,
            string? problem = null)
        {
            var current = problem is null;
            var subscription = current ? client.SubscriptionId : string.Empty;
            var variants = configurations.Select(row => Configuration(row, parents[row.InterfaceId].Name, links, current)).ToArray();
            var available = hosts ?? [];
            return new XrayClientView(id, client.Name, subscription, status, problem, policy, traffic, variants, available);
        }
    }

    private static IReadOnlyList<XrayClientHost> AvailableHosts(
        XrayInterfaceInventory inventory,
        IReadOnlyList<XrayInterfaceEntity> bindings)
    {
        var choices = new List<XrayClientHost>();
        foreach (var row in inventory.Inbounds)
        {
            var binding = bindings.FirstOrDefault(item => item.PanelId == inventory.PanelId
                && item.InboundId == row.Inbound.Id && item.Tag == row.Inbound.Tag);
            if (binding is null)
            {
                continue;
            }
            foreach (var variant in row.Fields.PublishedVariants ?? [])
            {
                var name = binding.Name + " · " + (variant.Remark.Length > 0 ? variant.Remark : variant.Id);
                var choice = new XrayClientHost(variant.Id, name);
                choices.Add(choice);
            }
        }
        return [.. choices.GroupBy(choice => choice.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single())];
    }

    public Task<bool> CreateAsync(Guid interfaceId, XrayConfigurationRequest request, CancellationToken ct) =>
        CreateCoreAsync(interfaceId, request, null, ct);

    internal async Task EnsurePersonalAsync(
        Guid interfaceId,
        Guid bindingId,
        Guid deviceId,
        string name,
        CancellationToken ct,
        bool delegated = false)
    {
        RequireNative(deviceId);
        var request = new XrayConfigurationRequest(bindingId, name, string.Empty);
        if (!await CreateCoreAsync(interfaceId, request, deviceId, ct, delegated).ConfigureAwait(false))
        {
            throw new XrayFailure("xray-not-confirmed");
        }
    }

    private async Task<bool> CreateCoreAsync(
        Guid interfaceId,
        XrayConfigurationRequest request,
        Guid? deviceId,
        CancellationToken ct,
        bool delegated = false)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        var id = request.Id;
        var owner = request.ClientId ?? id;
        var mayCreate = request.ClientId is null;
        if (id == Guid.Empty || owner == Guid.Empty || mayCreate && !ValidName(name))
        {
            throw new XrayFailure("xray-client-request");
        }

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var binding = await ManagedInterfaceAsync(interfaceId, ct).ConfigureAwait(false);
            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            var row = EnsureCurrent(binding, inventory);
            if (deviceId.HasValue && (!row.Inbound.Enabled || row.Fields.ExcludeFromSubscription == true))
            {
                throw new XrayFailure("xray-routing-core");
            }
            var personalId = delegated ? null : deviceId;
            var delegatedId = delegated ? deviceId : null;
            var account = deviceId.HasValue
                ? await _db.XrayClients.SingleOrDefaultAsync(one => one.PanelId == binding.PanelId
                    && one.PersonalDeviceId == personalId && one.DelegatedDeviceId == delegatedId, ct).ConfigureAwait(false)
                : await _db.XrayClients.FindAsync([owner], ct).ConfigureAwait(false);
            var newAccount = account is null;
            var creatingClient = mayCreate && (!deviceId.HasValue || newAccount);
            if (account is not null)
            {
                if (account.PersonalDeviceId != personalId || account.DelegatedDeviceId != delegatedId
                    || account.PanelId != binding.PanelId
                    || creatingClient && (account.Name != name
                    || request.SubscriptionId is not null && request.SubscriptionId != account.SubscriptionId))
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
                if (creatingClient)
                {
                    var original = await _db.XrayConfigurations.FindAsync([id], ct).ConfigureAwait(false);
                    if (original is null || original.InterfaceId != interfaceId || original.ClientId != id)
                    {
                        throw new XrayFailure("xray-identity-conflict");
                    }
                }
            }
            else
            {
                if (!creatingClient)
                {
                    throw new XrayFailure("xray-client-missing");
                }
                if (deviceId.HasValue && await _db.XrayClients.AnyAsync(one => one.Id == id, ct).ConfigureAwait(false))
                {
                    throw new XrayFailure("xray-identity-conflict");
                }

                var secret = Guid.NewGuid();
                var email = "ag-" + id.ToString("N");
                var subscription = SubscriptionId(request.SubscriptionId, create: true);
                account = Account(id, binding.PanelId, email, name, subscription, secret);
                account.PersonalDeviceId = personalId;
                account.DelegatedDeviceId = delegatedId;
            }

            if (_clients is IXrayClientCommitter local)
            {
                var existing = await FindBindingAsync(account, interfaceId, id, ct).ConfigureAwait(false);
                if (deviceId.HasValue && existing is not null && existing.Id != id)
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
                var entry = existing ?? new XrayConfigurationEntity
                {
                    Id = id, ClientId = account.Id, Client = account, InterfaceId = interfaceId
                };
                var command = ClientOperation(entry, binding, row.Inbound.Id, attachExisting: !creatingClient);
                if (entry.Ready && (!deviceId.HasValue || inventory.CoreState == "running"))
                {
                    var member = XrayClientState.Member(row, account.ProviderEmail);
                    if (HasCredential(member, command.Credential))
                    {
                        return true;
                    }
                }

                var result = await local.CommitBindingAsync(command, true, Stage, ct).ConfigureAwait(false);
                EnsureRecorded(result);
                if (existing is not null)
                {
                    _db.Entry(existing).State = EntityState.Detached;
                }
                return true;

                void Stage(AppDbContext db)
                {
                    if (newAccount)
                    {
                        db.XrayClients.Add(account);
                    }
                    var copy = new XrayConfigurationEntity
                    {
                        Id = entry.Id, ClientId = entry.ClientId, InterfaceId = entry.InterfaceId
                    };
                    if (existing is null)
                    {
                        db.XrayConfigurations.Add(copy);
                    }
                    else
                    {
                        db.XrayConfigurations.Attach(copy);
                    }
                    copy.Ready = true;
                }
            }

            if (newAccount)
            {
                _db.XrayClients.Add(account);
            }

            var configuration = await FindOrCreateBindingAsync(account, interfaceId, id, ct).ConfigureAwait(false);
            if (configuration.Ready)
            {
                return true;
            }

            var operation = ClientOperation(configuration, binding, row.Inbound.Id, attachExisting: !creatingClient);
            var response = await _clients.EnsureVlessClientAsync(operation, ct).ConfigureAwait(false);
            if (response.State == XrayChangeState.Unknown)
            {
                return false;
            }
            EnsureRecorded(response);
            configuration.Ready = true;
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ImportCandidatesAsync(Guid interfaceId, CancellationToken ct)
    {
        var binding = await ManagedInterfaceAsync(interfaceId, ct).ConfigureAwait(false);
        var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
        var row = EnsureCurrent(binding, inventory);
        var entries = XrayJson.Field(row.Settings, "clients");
        if (entries.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var personal = await _db.XrayClients.AsNoTracking()
            .Where(one => one.PanelId == binding.PanelId && (one.PersonalDeviceId != null || one.DelegatedDeviceId != null))
            .Select(one => one.ProviderEmail).ToListAsync(ct).ConfigureAwait(false);
        var managed = personal.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. entries.EnumerateArray().Where(member => ReadVlessId(member) != Guid.Empty)
            .Select(member => XrayJson.String(member, "email")).Where(ValidProviderEmail)
            .Where(email => !managed.Contains(email))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
    }

    public async Task<Guid> ImportAsync(XrayImportRequest request, CancellationToken ct)
    {
        var email = request.Email;
        if (!ValidProviderEmail(email))
        {
            throw new XrayFailure("xray-client-request");
        }

        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var binding = await ManagedInterfaceAsync(request.InterfaceId, ct).ConfigureAwait(false);
            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            var row = EnsureCurrent(binding, inventory);
            var member = XrayClientState.Member(row, email);
            var secret = ReadVlessId(member);
            if (secret == Guid.Empty)
            {
                throw new XrayFailure("xray-client-missing");
            }

            var actualEmail = XrayJson.String(member, "email");
            var account = await _db.XrayClients.SingleOrDefaultAsync(one => one.PanelId == binding.PanelId
                && one.ProviderEmail == actualEmail, ct).ConfigureAwait(false);
            if (account is null)
            {
                var id = Guid.NewGuid();
                var name = actualEmail.Length <= ClientRules.MaxNameLength ? actualEmail : actualEmail[..ClientRules.MaxNameLength];
                var subscription = SubscriptionId(null, create: true);
                account = Account(id, binding.PanelId, actualEmail, name, subscription, secret);
                _db.XrayClients.Add(account);
            }
            else if (account.PersonalDeviceId.HasValue || account.DelegatedDeviceId.HasValue || ReadCredential(account) != secret)
            {
                throw new XrayFailure("xray-identity-conflict");
            }

            var bindingId = Guid.NewGuid();
            var configuration = await FindOrCreateBindingAsync(account, binding.Id, bindingId, ct, ready: true).ConfigureAwait(false);
            if (!configuration.Ready)
            {
                configuration.Ready = true;
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            return account.Id;
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task SetPolicyAsync(
        Guid id,
        XrayClientPolicy policy,
        string? expectedRevision,
        CancellationToken ct)
    {
        if (policy.ExpiryTime is < -3155760000000 or > 253402300799999 || policy.TrafficLimit < 0 || policy.IpLimit < 0
            || policy.LimitHwid < 0
            || policy.Group is null || policy.Group.Length > ClientRules.MaxNameLength || policy.Group.Any(char.IsControl))
        {
            throw new XrayFailure("xray-client-policy");
        }

        policy = policy with { Group = policy.Group.Trim() };
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var client = await PersonalXrayBindings.IndependentClients(_db)
                .SingleOrDefaultAsync(one => one.Id == id, ct).ConfigureAwait(false)
                ?? throw new XrayFailure("xray-client-missing");
            await CheckClientAsync(client, ct).ConfigureAwait(false);
            var configurations = await ClientConfigurationsAsync(id, ct).ConfigureAwait(false);
            var bindings = await BindingsAsync(configurations, ct).ConfigureAwait(false);
            var targets = bindings.Where(one => one.Managed && one.PendingOperation is null && one.InboundId.HasValue)
                .ToDictionary(one => one.InboundId!.Value, one => one.Tag);
            var secret = ReadCredential(client);
            var identity = new XrayClientIdentity(client.PanelId, client.ProviderEmail, secret);
            var result = await _policies.SetPolicyAsync(identity, policy, targets, expectedRevision, ct).ConfigureAwait(false);
            EnsureRecorded(result);
        }
        finally
        {
            _writes.Release();
        }
    }

    public Task RemoveAsync(Guid id, CancellationToken ct) =>
        RemoveCoreAsync(id, null, null, ct);

    internal Task RemovePersonalAsync(
        Guid interfaceId,
        Guid bindingId,
        Guid deviceId,
        CancellationToken ct,
        bool delegated = false)
    {
        RequireNative(deviceId);
        return RemoveCoreAsync(bindingId, interfaceId, deviceId, ct, delegated);
    }

    private void RequireNative(Guid deviceId)
    {
        if (deviceId == Guid.Empty || !_interfaces.OwnsInbounds || _clients is not IXrayClientCommitter)
        {
            throw new XrayFailure("xray-read-only");
        }
    }

    private async Task RemoveCoreAsync(
        Guid id,
        Guid? interfaceId,
        Guid? deviceId,
        CancellationToken ct,
        bool delegated = false)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var personalId = delegated ? null : deviceId;
            var delegatedId = delegated ? deviceId : null;
            var configuration = await _db.XrayConfigurations.Include(one => one.Client)
                .SingleOrDefaultAsync(one => one.Id == id, ct).ConfigureAwait(false);
            if (configuration is null)
            {
                if (deviceId.HasValue && await _db.XrayConfigurations.AnyAsync(one =>
                    one.Client.PersonalDeviceId == personalId && one.Client.DelegatedDeviceId == delegatedId
                    && one.InterfaceId == interfaceId, ct).ConfigureAwait(false))
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
                return;
            }

            if (configuration.Client.PersonalDeviceId != personalId || configuration.Client.DelegatedDeviceId != delegatedId
                || interfaceId.HasValue && configuration.InterfaceId != interfaceId)
            {
                throw new XrayFailure("xray-identity-conflict");
            }
            var binding = await _db.XrayInterfaces.FindAsync([configuration.InterfaceId], ct).ConfigureAwait(false);
            if (binding is null || binding.PanelId != configuration.Client.PanelId)
            {
                throw new XrayFailure("xray-identity-conflict");
            }
            var current = await _interfaces.IsCurrentAsync(binding.PanelId, ct).ConfigureAwait(false);
            if (deviceId.HasValue && !current)
            {
                throw new XrayFailure("xray-panel-changed");
            }
            if (current)
            {
                RequireManaged(binding);
                var operation = ClientOperation(configuration, binding, binding.InboundId!.Value, attachExisting: false);
                if (_clients is IXrayClientCommitter local)
                {
                    var last = deviceId.HasValue && !await _db.XrayConfigurations.AnyAsync(one =>
                        one.ClientId == configuration.ClientId && one.Id != id, ct).ConfigureAwait(false);
                    operation = operation with { RemoveAccount = last };
                    var removed = await local.CommitBindingAsync(operation, false, Stage, ct).ConfigureAwait(false);
                    EnsureRecorded(removed);
                    _db.Entry(configuration).State = EntityState.Detached;
                    if (last)
                    {
                        _db.Entry(configuration.Client).State = EntityState.Detached;
                    }
                    return;

                    void Stage(AppDbContext db)
                    {
                        var copy = (XrayConfigurationEntity)_db.Entry(configuration).CurrentValues.ToObject();
                        db.XrayConfigurations.Remove(copy);
                        if (last)
                        {
                            var account = (XrayClientEntity)_db.Entry(configuration.Client).CurrentValues.ToObject();
                            db.XrayClients.Remove(account);
                        }
                    }
                }
                var result = await _clients.DetachVlessClientAsync(operation, ct).ConfigureAwait(false);
                EnsureRecorded(result);
            }
            _db.XrayConfigurations.Remove(configuration);
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task SetSubscriptionAsync(Guid id, XraySubscriptionRequest request, bool isClientId, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var owner = isClientId ? id : await _db.XrayConfigurations.Where(one => one.Id == id && one.Ready)
                .Select(one => one.ClientId).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            var account = await PersonalXrayBindings.IndependentClients(_db)
                .SingleOrDefaultAsync(one => one.Id == owner, ct).ConfigureAwait(false)
                ?? throw new XrayFailure("xray-client-missing");
            await CheckClientAsync(account, ct).ConfigureAwait(false);
            account.SubscriptionId = SubscriptionId(request.SubscriptionId, create: false);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    public Task<XraySubscription?> ReadXrayAsync(string id, CancellationToken ct) => ReadXrayAsync(id, null, ct);

    public async Task<XraySubscription?> ReadXrayAsync(
        string id,
        XraySubscriptionQuery? query,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        var rows = await PersonalXrayBindings.IndependentConfigurations(_db).AsNoTracking().Include(one => one.Client)
            .Where(one => one.Ready && one.Client.SubscriptionId == id)
            .OrderBy(one => one.Client.Name).ThenBy(one => one.Id).ToListAsync(ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var bindings = await BindingsAsync(rows, ct).ConfigureAwait(false);
        try
        {
            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            var profiles = await LinksAsync(inventory, bindings, rows, subscription: true, ct, query).ConfigureAwait(false);
            var members = profiles.Select(profile => profile.Id).ToArray();
            var stillSubscribed = await PersonalXrayBindings.IndependentConfigurations(_db).AsNoTracking().CountAsync(
                one => members.Contains(one.Id) && one.Ready && one.Client.SubscriptionId == id, ct).ConfigureAwait(false);
            return stillSubscribed == members.Length ? new XraySubscription(profiles) : new XraySubscription([], false);
        }
        catch (XrayFailure ex)
        {
            _logger.LogDebug(ex, "Could not build the Xray subscription");
            return new XraySubscription([], false);
        }
    }

    private async Task<IReadOnlyList<XraySubscriptionMember>> LinksAsync(
        XrayInterfaceInventory inventory,
        IReadOnlyList<XrayInterfaceEntity> bindings,
        IReadOnlyList<XrayConfigurationEntity> configs,
        bool subscription,
        CancellationToken ct,
        XraySubscriptionQuery? query = null)
    {
        if (!_interfaces.OwnsInbounds && bindings.Any(binding => binding.PanelId != inventory.PanelId))
        {
            throw new XrayFailure("xray-panel-changed");
        }

        var parents = bindings.Where(binding => binding.PanelId == inventory.PanelId).ToDictionary(one => one.Id);
        var ready = configs.Where(config => config.Ready && config.Client.PanelId == inventory.PanelId
            && parents.ContainsKey(config.InterfaceId)
            && (query?.MemberId is null || query.MemberId == "xray-" + config.Id.ToString("D"))).ToArray();
        if (ready.Length == 0)
        {
            return [];
        }
        var rows = inventory.Inbounds.ToDictionary(row => row.Inbound.Id);
        var externalSites = _interfaces.OwnsInbounds
            ? null
            : await _inventory.ListHostsAsync(ct, inventory.PanelId).ConfigureAwait(false);
        var panelHost = Uri.TryCreate(inventory.Address, UriKind.Absolute, out var panel) ? panel.Host : string.Empty;
        var ordered = ready.OrderBy(config =>
        {
            var binding = parents[config.InterfaceId];
            var sort = binding.InboundId is { } id && rows.TryGetValue(id, out var row)
                ? XrayJson.Number(row.Data, "subSortIndex") : 0;
            return !_interfaces.OwnsInbounds && sort == 0 ? 1 : sort;
        }).ThenBy(config => config.Client.Name, StringComparer.Ordinal).ThenBy(config => config.Id);
        var traffic = ready.Select(config => config.Client.ProviderEmail).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(email => email, email => XrayClientState.Traffic(inventory.Inbounds, email), StringComparer.OrdinalIgnoreCase);
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var result = new List<XraySubscriptionMember>();
        var permissions = new Dictionary<(Guid, bool), XraySubscriptionAccess>();
        var issuer = Guid.Empty;
        var required = default(XraySubscriptionMember);
        var refusal = default(string);
        var checkAdmission = subscription && _interfaces.OwnsInbounds && _admission is not null
            && await _db.ProfileAdmissions.AsNoTracking().AnyAsync(ct).ConfigureAwait(false);
        if (query?.RequiredProfile is { } profile)
        {
            var target = ready.SingleOrDefault(item => item.Id == profile);
            if (target is null)
            {
                return [];
            }
            required = await PublishAsync(target).ConfigureAwait(false);
            if (required is null)
            {
                if (refusal is not null)
                {
                    query.Deny?.Invoke(refusal);
                }
                return [];
            }
        }

        foreach (var config in ordered)
        {
            var published = config.Id == required?.Id ? required : await PublishAsync(config).ConfigureAwait(false);
            if (published is not null)
            {
                result.Add(published);
            }
        }

        if (result.Count == 0 && refusal is not null)
        {
            query?.Deny?.Invoke(refusal);
        }
        return result;

        async Task<XraySubscriptionMember?> PublishAsync(XrayConfigurationEntity config)
        {
            var binding = parents[config.InterfaceId];
            if (binding.InboundId is not { } id || !rows.TryGetValue(id, out var row)
                || row.Inbound.Tag != binding.Tag || !row.Inbound.Enabled
                || subscription && (XrayJson.Flag(row.Data, "excludeFromSub") || XrayJson.Flag(row.Data, "excludeFromSubscription")))
            {
                return null;
            }

            var secret = ReadCredential(config.Client);
            var email = config.Client.ProviderEmail;
            var member = XrayClientState.Member(row, email);
            if (!HasCredential(member, secret))
            {
                return null;
            }
            var policy = XrayClientState.Policy(member);
            var memberState = XrayClientState.Status(policy, traffic[email], now);
            if (memberState != "active")
            {
                return null;
            }

            var sites = externalSites ?? row.Fields.PublishedVariants ?? [];
            var hosts = sites;
            var allowDirect = true;
            var rule = AdmissionResult.Open;
            var bindingId = config.Id.ToString("D");
            if (checkAdmission)
            {
                rule = await _admission!.ReadAsync("xray", bindingId, ct).ConfigureAwait(false);
                if (rule.Restricted && query?.RequiredProfile != config.Id)
                {
                    if (query is null || !query.AmneziaGeo && !query.DeviceDownload && !query.DevicePreview)
                    {
                        return null;
                    }

                    if (!query.AmneziaGeo || query.Device is not null)
                    {
                        rule = await _admission.AdmitAsync("xray", bindingId, query.Device, query.AmneziaGeo, false, ct)
                            .ConfigureAwait(false);
                        if (rule.Error is { } reason && (!query.DeviceDownload || reason != "access-unavailable"))
                        {
                            refusal ??= reason;
                            return null;
                        }
                    }
                    if (query.DevicePreview && rule.Secret is null)
                    {
                        return null;
                    }
                }
            }
            if (subscription)
            {
                var import = rule.Restricted && query is { DeviceDownload: false, Connect: false };
                if (policy.LimitHwid > 0 && query?.Device is null && !import)
                {
                    refusal ??= "device-id-required";
                    return null;
                }
                if (policy.HostIds is { Length: > 0 } selected && !sites.Any(site =>
                        !site.Hidden && !site.Disabled && selected.Contains(site.Id, StringComparer.Ordinal)))
                {
                    return null;
                }

                var preview = import || rule.BindDevice;
                var key = (config.ClientId, preview);
                if (!permissions.TryGetValue(key, out var access))
                {
                    if (checkAdmission && policy.LimitHwid is > 0 && query?.Device is { } device)
                    {
                        var hash = NativeXrayAccess.Fingerprint(secret, device);
                        var slot = await XrayAdmissionDevices.InspectAsync(_db, config.ClientId, hash, policy.LimitHwid.Value, ct)
                            .ConfigureAwait(false);
                        if (slot == XrayAdmissionDevices.Slot.Full)
                        {
                            refusal ??= "device-mismatch";
                            return null;
                        }
                        preview |= slot == XrayAdmissionDevices.Slot.Bound;
                    }
                    var identity = new XrayClientIdentity(inventory.PanelId, email, secret);
                    access = await _subscriptions.ReadAccessAsync(identity, query?.Device, ct, preview).ConfigureAwait(false);
                    permissions.Add(key, access);
                }

                if (!access.Allowed)
                {
                    if (policy.LimitHwid > 0)
                    {
                        refusal ??= "device-mismatch";
                    }
                    return null;
                }

                if (access.HostIds is { } hostIds)
                {
                    allowDirect = false;
                    hosts = [.. sites.Where(site => hostIds.Contains(site.Id))];
                    if (!hosts.Any(site => site.InboundIds.Contains(row.Inbound.Id)))
                    {
                        return null;
                    }
                }
            }

            var name = config.DisplayName ?? config.Client.Name;
            var variants = XrayPublication.Build(binding, row, hosts, panelHost, name, secret,
                subscription, allowDirect, _interfaces.OwnsInbounds);
            if (variants.Length == 0)
            {
                return null;
            }
            if (rule.Restricted && (query?.RequiredProfile != config.Id || query.AmneziaGeo))
            {
                if (query is { AmneziaGeo: true, Host.Length: > 0 } && _tickets is not null)
                {
                    var identity = await _identity.GetSigningIdentityAsync(ct).ConfigureAwait(false);
                    variants = _tickets.Add(variants, identity, query.Host, config.InterfaceId, config.Id,
                        config.Client.SubscriptionId, config.Client.Credential);
                }
                else if (query is { AmneziaGeo: false } && (query.DeviceDownload || query.DevicePreview))
                {
                    var accepted = await _admission!.AdmitAsync("xray", bindingId, query.Device, false, query.DeviceDownload, ct)
                        .ConfigureAwait(false);
                    if (accepted.Secret is null || accepted.Error is not null)
                    {
                        refusal ??= accepted.Error ?? "access-unavailable";
                        return null;
                    }

                    var credential = XrayAdmissionMap.Credential(accepted.Secret);
                    variants = XrayPublication.Build(binding, row, hosts, panelHost, name, credential,
                        subscription, allowDirect, _interfaces.OwnsInbounds);
                }
                else
                {
                    return null;
                }
            }
            var expiresAt = policy.ExpiryTime is > 0 and <= 253402300799999
                ? DateTimeOffset.FromUnixTimeMilliseconds(policy.ExpiryTime)
                : default(DateTimeOffset?);
            var settings = default(ClientSettingsSnapshot);
            if (query?.IncludeClientSettings == true && config.ClientSettingsJson is not null)
            {
                if (issuer == Guid.Empty)
                {
                    issuer = await _identity.GetIdentityAsync(ct).ConfigureAwait(false);
                }

                var profileId = config.Id.ToString("D");
                settings = PublishedSettings.For(issuer, profileId, "xray", config.ClientSettingsJson);
            }

            return new XraySubscriptionMember(config.Id, name, variants, expiresAt)
            {
                RequiresDevice = policy.LimitHwid > 0 || rule.Restricted,
                ClientSettings = settings
            };
        }
    }

    private async Task<XrayInterfaceEntity> ManagedInterfaceAsync(Guid id, CancellationToken ct)
    {
        var binding = await _db.XrayInterfaces.FindAsync([id], ct).ConfigureAwait(false);
        return RequireManaged(binding);
    }

    private static XrayInterfaceEntity RequireManaged(XrayInterfaceEntity? binding)
    {
        if (binding is not { Managed: true, InboundId: not null, PendingOperation: null })
        {
            throw new XrayFailure("xray-read-only");
        }
        return binding;
    }

    private async Task CheckClientAsync(XrayClientEntity client, CancellationToken ct)
    {
        if (!await _interfaces.IsCurrentAsync(client.PanelId, ct).ConfigureAwait(false))
        {
            throw new XrayFailure("xray-panel-changed");
        }
    }

    private static XrayInterfaceSnapshot EnsureCurrent(XrayInterfaceEntity binding, XrayInterfaceInventory inventory)
    {
        CheckPanel(binding.PanelId, inventory);
        var row = inventory.Inbounds.SingleOrDefault(one => one.Inbound.Id == binding.InboundId);
        if (row is not { Editable: true, Inbound.Local: true } || row.Inbound.Tag != binding.Tag)
        {
            throw new XrayFailure("xray-identity-conflict");
        }
        return row;
    }

    private async Task<XrayConfigurationEntity?> FindBindingAsync(
        XrayClientEntity client,
        Guid interfaceId,
        Guid id,
        CancellationToken ct)
    {
        var requested = await _db.XrayConfigurations.FindAsync([id], ct).ConfigureAwait(false);
        if (requested is not null && (requested.InterfaceId != interfaceId || requested.ClientId != client.Id))
        {
            throw new XrayFailure("xray-identity-conflict");
        }

        var existing = requested ?? await _db.XrayConfigurations.SingleOrDefaultAsync(
            one => one.ClientId == client.Id && one.InterfaceId == interfaceId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            existing.Client = client;
        }
        return existing;
    }

    private async Task<XrayConfigurationEntity> FindOrCreateBindingAsync(
        XrayClientEntity client,
        Guid interfaceId,
        Guid id,
        CancellationToken ct,
        bool ready = false)
    {
        var existing = await FindBindingAsync(client, interfaceId, id, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        var binding = new XrayConfigurationEntity { Id = id, ClientId = client.Id, Client = client, InterfaceId = interfaceId, Ready = ready };
        _db.XrayConfigurations.Add(binding);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return binding;
    }

    private async Task<List<XrayConfigurationEntity>> ClientConfigurationsAsync(Guid id, CancellationToken ct) =>
        await PersonalXrayBindings.IndependentConfigurations(_db).AsNoTracking().Include(one => one.Client).Where(one => one.ClientId == id)
            .OrderBy(one => one.InterfaceId).ThenBy(one => one.Id).ToListAsync(ct).ConfigureAwait(false);

    private async Task<List<XrayInterfaceEntity>> BindingsAsync(
        IReadOnlyCollection<XrayConfigurationEntity> configs,
        CancellationToken ct)
    {
        var ids = configs.Select(one => one.InterfaceId).Distinct().ToArray();
        return await _db.XrayInterfaces.AsNoTracking().Where(one => ids.Contains(one.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    private XrayClientCreate ClientOperation(
        XrayConfigurationEntity configuration,
        XrayInterfaceEntity binding,
        int inboundId,
        bool attachExisting)
    {
        var client = configuration.Client;
        var credential = ReadCredential(client);
        var personal = client.PersonalDeviceId.HasValue || client.DelegatedDeviceId.HasValue;
        return new XrayClientCreate(client.Id, inboundId, binding.Tag, credential, binding.PanelId, client.ProviderEmail, attachExisting)
        {
            PersonalBindingId = personal ? configuration.Id : null
        };
    }

    private XrayClientEntity Account(Guid id, string panel, string email, string name, string subscription, Guid credential)
    {
        var key = id.ToString("N");
        var protector = _credentials.CreateProtector(key);
        var raw = credential.ToString("D");
        var protectedKey = protector.Protect(raw);
        return new XrayClientEntity
        {
            Id = id, PanelId = panel, ProviderEmail = email, Name = name, SubscriptionId = subscription, Credential = protectedKey
        };
    }

    private Guid ReadCredential(XrayClientEntity client)
    {
        try
        {
            var scope = client.Id.ToString("N");
            var protector = _credentials.CreateProtector(scope);
            var secret = protector.Unprotect(client.Credential);
            return Guid.Parse(secret);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            _logger.LogError(ex, "Could not read the Xray configuration credential");
            throw new XrayFailure("xray-operation-unreadable");
        }
    }

    private static XrayConfigurationView Configuration(
        XrayConfigurationEntity row,
        string interfaceName,
        Dictionary<Guid, string[]>? links,
        bool current)
    {
        var offered = links?.GetValueOrDefault(row.Id) ?? [];
        var subscription = current ? row.Client.SubscriptionId : string.Empty;
        var name = row.DisplayName ?? row.Client.Name;
        return new XrayConfigurationView(row.Id, row.ClientId, row.InterfaceId, interfaceName,
            name, subscription, row.Ready, offered);
    }

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= ClientRules.MaxNameLength && !name.Any(char.IsControl);

    private static bool ValidProviderEmail(string? email) =>
        email is { Length: > 0 and <= 256 } && email is not ("." or "..")
        && !email.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or '%');

    private static Guid ReadVlessId(JsonElement member)
    {
        var identifier = XrayJson.String(member, "id");
        return Guid.TryParse(identifier, out var held) ? held : Guid.Empty;
    }

    private static bool HasCredential(JsonElement member, Guid credential) => ReadVlessId(member) == credential;

    private static void EnsureRecorded<T>(XrayChange<T> result) where T : class
    {
        if (result.State != XrayChangeState.Recorded)
        {
            throw new XrayFailure(result.Code ?? "xray-not-confirmed");
        }
    }

    private static void CheckPanel(string panel, XrayInterfaceInventory inventory)
    {
        if (panel != inventory.PanelId)
        {
            throw new XrayFailure("xray-panel-changed");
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
