using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record PersonalHappGrant(Guid Subscription, Guid Device, string Token)
{
    public override string ToString() => nameof(PersonalHappGrant);
}

internal sealed class PersonalHappInvitations
{
    private readonly IDataProtector _protector;
    private readonly ILogger<PersonalHappInvitations> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalHappInvitations(IDataProtectionProvider provider, ILogger<PersonalHappInvitations> logger)
    {
        _logger = logger;
        _protector = provider.CreateProtector("AmneziaGeo.PersonalHapp.v1");
    }

    internal string Issue(PersonalHappGrant grant)
    {
        var payload = JsonSerializer.Serialize(grant);
        return _protector.Protect(payload);
    }

    internal PersonalHappGrant? Read(string ticket, Guid subscription)
    {
        if (ticket.Length is < 32 or > 2048)
        {
            return null;
        }

        try
        {
            var payload = _protector.Unprotect(ticket);
            var grant = JsonSerializer.Deserialize<PersonalHappGrant>(payload);
            return grant is { Device: var device } && device != Guid.Empty && grant.Subscription == subscription
                ? grant : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            _logger.LogDebug(ex, "Invalid personal Happ invitation");
            return null;
        }
    }
}
