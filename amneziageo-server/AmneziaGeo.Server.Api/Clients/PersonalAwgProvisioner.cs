using System.Globalization;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class PersonalAwgProvisioner : IPersonalProvisioner
{
    private readonly AppDbContext _db;
    private readonly ConfigStore _configs;
    private readonly ClientStore _clients;
    private readonly EndpointKeeper _keeper;
    private readonly ClientHost _host;
    private readonly EndpointHost _endpoints;
    private readonly RouteApplier _routes;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAwgProvisioner(
        AppDbContext db,
        ConfigStore configs,
        ClientStore clients,
        EndpointKeeper keeper,
        ClientHost host,
        EndpointHost endpoints,
        RouteApplier routes)
    {
        _db = db;
        _configs = configs;
        _clients = clients;
        _keeper = keeper;
        _host = host;
        _endpoints = endpoints;
        _routes = routes;
    }

    public AccessProtocol Protocol => AccessProtocol.Awg;

    public async Task EnsureAsync(PersonalGrant grant, CancellationToken ct)
    {
        using var hold = await _keeper.HoldAsync(ct).ConfigureAwait(false);
        var configId = Number(grant.InterfaceId);
        var endpoint = await _configs.FindAsync(configId, ct).ConfigureAwait(false);
        if (endpoint is not { IsEnabled: true })
        {
            throw new InvalidOperationException("The selected AWG interface is unavailable.");
        }

        await BindAsync(grant, configId, ct).ConfigureAwait(false);
        await ApplyPeersAsync(endpoint, ct).ConfigureAwait(false);
        await RefreshAccessAsync(ct).ConfigureAwait(false);
    }

    public async Task RevokeAsync(PersonalGrant grant, CancellationToken ct)
    {
        if (grant.BindingId is null)
        {
            return;
        }

        using var hold = await _keeper.HoldAsync(ct).ConfigureAwait(false);
        var profile = await ProfileAsync(grant, ct).ConfigureAwait(false);
        if (profile.Allowed && !profile.Retiring || profile.BindingId != grant.BindingId)
        {
            throw new DbUpdateConcurrencyException("AWG revocation changed.");
        }

        var clientId = Number(grant.BindingId);
        var client = await _clients.FindAsync(clientId, ct).ConfigureAwait(false);
        if (client is not null)
        {
            var configId = Number(grant.InterfaceId);
            CheckInterface(client, configId);
            var endpoint = await _configs.FindAsync(configId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The assigned AWG interface is unavailable.");
            if (client.IsEnabled)
            {
                var disabled = await _clients.SwitchAsync(clientId, false, ct).ConfigureAwait(false);
                RequireMember(disabled);
            }

            await ApplyPeersAsync(endpoint, ct).ConfigureAwait(false);
            var removed = await _clients.RemoveAsync(clientId, ct).ConfigureAwait(false);
            RequireMember(removed);
        }

        await RefreshAccessAsync(ct).ConfigureAwait(false);
    }

    private async Task BindAsync(
        PersonalGrant grant,
        long configId,
        CancellationToken ct)
    {
        var transaction = await _db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var profile = await ProfileAsync(grant, ct).ConfigureAwait(false);
            if (!profile.Allowed || profile.Retiring || grant.BindingId is not null && profile.BindingId != grant.BindingId)
            {
                throw new DbUpdateConcurrencyException("AWG assignment changed.");
            }

            if (profile.BindingId is null)
            {
                var name = MemberName(grant);
                var available = await _clients.FreeNameAsync(name, ct).ConfigureAwait(false);
                var draft = new TunnelClient
                {
                    Name = available,
                    ConfigId = configId,
                    TemplateId = grant.TemplateId,
                    Inbound = ClientInbound.Endpoint,
                };
                var keyed = ClientDefaults.Keyed(draft);
                var added = await _clients.AddAsync(keyed, ct).ConfigureAwait(false);
                var client = RequireMember(added);
                profile.BindingId = client.Id.ToString(CultureInfo.InvariantCulture);
                await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            else
            {
                var clientId = Number(profile.BindingId);
                var client = await _clients.FindAsync(clientId, ct).ConfigureAwait(false);
                if (client is not { IsEnabled: true })
                {
                    throw new InvalidOperationException("The assigned AWG client is unavailable.");
                }

                CheckInterface(client, configId);
                if (client.TemplateId != grant.TemplateId)
                {
                    var updated = client with { TemplateId = grant.TemplateId };
                    var changed = await _clients.ChangeAsync(clientId, updated, ct, configId).ConfigureAwait(false);
                    RequireMember(changed);
                }
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private Task<PersonalProfileEntity> ProfileAsync(PersonalGrant grant, CancellationToken ct) =>
        _db.PersonalProfiles.SingleAsync(p => p.Id == grant.ProfileId && p.DeviceId == grant.DeviceId
            && p.ServerId == grant.ServerId && p.Protocol == AccessProtocol.Awg && p.InterfaceId == grant.InterfaceId, ct);

    private async Task ApplyPeersAsync(ServerConfig endpoint, CancellationToken ct)
    {
        var members = await _clients.ListAsync(endpoint.Id, ct).ConfigureAwait(false);
        var result = await _host.SyncAsync(endpoint, members, [], ct, allowDisabled: true).ConfigureAwait(false);
        if (!result.IsDone)
        {
            throw new InvalidOperationException("AWG peers could not be applied.");
        }
    }

    private async Task RefreshAccessAsync(CancellationToken ct)
    {
        var endpoints = await _configs.ListAsync(ct).ConfigureAwait(false);
        var clients = await _clients.ListAsync(ct).ConfigureAwait(false);
        var firewall = await _endpoints.FirewallAsync(endpoints, clients, ct).ConfigureAwait(false);
        if (!firewall.IsDone)
        {
            throw new InvalidOperationException("AWG access could not be applied.");
        }

        await _routes.FollowClientsAsync(ct).ConfigureAwait(false);
    }

    private static void CheckInterface(TunnelClient client, long configId)
    {
        if (client.ConfigId != configId)
        {
            throw new DbUpdateConcurrencyException("AWG interface changed.");
        }
    }

    private static TunnelClient RequireMember(ClientResult result)
    {
        if (!result.IsOk || result.Record is null)
        {
            throw new InvalidOperationException(result.Code);
        }

        return result.Record;
    }

    private static long Number(string id) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : throw new InvalidOperationException("Invalid AWG identifier.");

    private static string MemberName(PersonalGrant grant)
    {
        var label = $"{grant.OwnerName}-{grant.DeviceName}";
        var ascii = label.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.').Take(40).ToArray();
        var name = new string(ascii).Trim('-', '_', '.');
        var suffix = grant.ProfileId.ToString("N")[..12];
        return name.Length > 0 ? $"{name}-{suffix}" : $"awg-{suffix}";
    }
}
