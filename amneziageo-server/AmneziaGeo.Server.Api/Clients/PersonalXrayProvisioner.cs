using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class PersonalXrayProvisioner : IPersonalProvisioner
{
    private readonly AppDbContext _db;
    private readonly XrayConfigurationService _configurations;
    private readonly XrayRouteSignal _routes;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalXrayProvisioner(
        AppDbContext db,
        XrayConfigurationService configurations,
        XrayRouteSignal routes)
    {
        _db = db;
        _configurations = configurations;
        _routes = routes;
    }

    public AccessProtocol Protocol => AccessProtocol.Xray;

    public async Task EnsureAsync(PersonalGrant grant, CancellationToken ct)
    {
        var (interfaceId, bindingId) = await CheckAsync(grant, true, ct).ConfigureAwait(false);
        var name = AccountName(grant);
        await _configurations.EnsurePersonalAsync(interfaceId, bindingId, grant.DeviceId, name, ct)
            .ConfigureAwait(false);
        _routes.Changed();
    }

    public async Task RevokeAsync(PersonalGrant grant, CancellationToken ct)
    {
        if (grant.BindingId is null)
        {
            return;
        }

        var (interfaceId, bindingId) = await CheckAsync(grant, false, ct).ConfigureAwait(false);
        await _configurations.RemovePersonalAsync(interfaceId, bindingId, grant.DeviceId, ct)
            .ConfigureAwait(false);
        _routes.Changed();
    }

    private async Task<(Guid Interface, Guid Binding)> CheckAsync(
        PersonalGrant grant,
        bool allowed,
        CancellationToken ct)
    {
        if (!Guid.TryParseExact(grant.InterfaceId, "D", out var interfaceId) || interfaceId == Guid.Empty
            || !Guid.TryParseExact(grant.BindingId, "D", out var bindingId) || bindingId == Guid.Empty)
        {
            throw new XrayFailure("xray-client-request");
        }

        var current = await _db.PersonalProfiles.AnyAsync(profile =>
            profile.Id == grant.ProfileId && profile.DeviceId == grant.DeviceId && profile.ServerId == grant.ServerId
            && profile.Protocol == AccessProtocol.Xray && profile.InterfaceId == grant.InterfaceId
            && profile.BindingId == grant.BindingId && (profile.Allowed && !profile.Retiring) == allowed, ct)
            .ConfigureAwait(false);
        if (!current)
        {
            throw new DbUpdateConcurrencyException("Xray assignment changed.");
        }

        return (interfaceId, bindingId);
    }

    private static string AccountName(PersonalGrant grant)
    {
        var label = $"{grant.OwnerName}-{grant.DeviceName}";
        var length = Math.Min(label.Length, ClientRules.MaxNameLength);
        if (char.IsHighSurrogate(label[length - 1]))
        {
            length--;
        }

        return label[..length];
    }
}
