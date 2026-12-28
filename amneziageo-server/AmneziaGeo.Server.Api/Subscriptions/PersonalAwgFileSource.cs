using System.Globalization;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed class PersonalAwgFileSource : IPersonalFileSource
{
    private readonly AppDbContext _db;
    private readonly FederationStore _servers;
    private readonly LocalComponents _components;
    private readonly SubscriptionFeed _feed;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAwgFileSource(
        AppDbContext db,
        FederationStore servers,
        LocalComponents components,
        SubscriptionFeed feed)
    {
        _db = db;
        _servers = servers;
        _components = components;
        _feed = feed;
    }

    public Task<PersonalFile?> ReadAsync(
        PersonalProfileEntity profile,
        string host,
        CancellationToken ct) => ReadBindingAsync(profile, host, ct);

    public async Task<PersonalFile?> ReadDelegatedAsync(
        DelegatedProfileEntity profile,
        string host,
        CancellationToken ct)
    {
        var granted = await DelegatedBindings.IsGrantedAsync(_db, profile, ct).ConfigureAwait(false);
        return granted ? await ReadBindingAsync(profile, host, ct).ConfigureAwait(false) : null;
    }

    private async Task<PersonalFile?> ReadBindingAsync(
        IProfileBinding profile,
        string host,
        CancellationToken ct)
    {
        if (!_components.Roles.Amnezia || profile.Protocol != AccessProtocol.Awg
            || !Number(profile.InterfaceId, out var endpoint) || !Number(profile.BindingId, out var member))
        {
            return null;
        }

        var local = await _servers.GetIdentityAsync(ct).ConfigureAwait(false);
        if (profile.ServerId != local)
        {
            return null;
        }

        var current = PersonalBindings.Available(_db, profile);
        var available = await current.AnyAsync(ct).ConfigureAwait(false);
        if (!available)
        {
            return null;
        }

        var sheet = await _feed.PersonalAsync(endpoint, member, host, ct).ConfigureAwait(false);
        return sheet is null ? null : new PersonalFile(sheet.Name, sheet.Link);
    }

    private static bool Number(string? value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id)
        && id > 0 && id.ToString(CultureInfo.InvariantCulture) == value;
}
