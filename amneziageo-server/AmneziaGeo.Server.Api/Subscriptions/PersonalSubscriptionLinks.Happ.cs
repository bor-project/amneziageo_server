using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed partial class PersonalSubscriptionLinks
{
    internal async Task<string?> HappInvitationAsync(
        Guid ownerId,
        Guid deviceId,
        string host,
        PersonalHappInvitations invitations,
        string format,
        string action,
        CancellationToken ct)
    {
        if (format is not ("happ" or "happ-json") || action is not ("add" or "onadd"))
        {
            return null;
        }

        var settings = _state.Current;
        if (!Current(settings))
        {
            return null;
        }

        var owner = await _owners.FindAsync(ownerId, ct).ConfigureAwait(false);
        if (owner is not { Enabled: true, Published: true })
        {
            return null;
        }

        var domain = SubscriptionAnswer.Name(settings, _running, host);
        var root = SubscriptionAnswer.PersonalRoot(settings, owner.SubscriptionId);
        var address = Address(settings, domain, root, protocol: null);
        if (address is null)
        {
            return null;
        }

        var token = await _devices.ReadTokenAsync(owner.Id, deviceId, ct).ConfigureAwait(false);
        if (token is null || !Current(settings))
        {
            return null;
        }

        var grant = new PersonalHappGrant(owner.SubscriptionId, deviceId, token);
        var ticket = invitations.Issue(grant);
        var query = $"format={format}&routing={action}&access={ticket}";
        var builder = new UriBuilder(address) { Query = query };
        return builder.Uri.AbsoluteUri;
    }
}
