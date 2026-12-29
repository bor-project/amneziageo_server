using System.Security.Cryptography;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;

namespace AmneziaGeo.Server.Api.Clients;

internal static class PersonalTokens
{
    internal static (string Hash, string Protected) Issue(IDataProtector root, Guid id)
    {
        var purpose = id.ToString("D");
        var protector = root.CreateProtector(purpose);
        var random = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexStringLower(random);
        var hash = RefreshTokenStore.Fingerprint(token);
        var lookup = Convert.ToHexStringLower(hash);
        var secret = protector.Protect(token);
        return (lookup, secret);
    }
}
