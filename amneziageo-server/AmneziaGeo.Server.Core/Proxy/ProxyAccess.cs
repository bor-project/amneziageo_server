using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AmneziaGeo.Server.Core.Proxy;

/// <summary>
/// Defines anonymous transport credentials.
/// </summary>
public static class ProxyAccess
{
    public const string AnonymousCredential = "f4514728-b141-4b09-a1fe-4a5a5f83cf51";
    private static readonly string _anonymousHttpIdentity = HttpIdentity(AnonymousCredential);

    /// <summary>
    /// Adds the anonymous protocol credential.
    /// </summary>
    public static IReadOnlyList<string> Credentials(IReadOnlyList<string> credentials, bool anonymous)
    {
        var named = credentials.Where(IsNamedCredential);
        return [.. (anonymous ? named.Append(AnonymousCredential) : named).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Identifies a credential that can authorize protected destinations.
    /// </summary>
    public static bool IsNamedCredential(string credential) => credential.Length > 0
        && !string.Equals(credential, AnonymousCredential, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks a supplied bearer token against the active credentials.
    /// </summary>
    public static bool ValidBearer(IReadOnlyList<string> credentials, string authorization)
    {
        if (ReadBearer(authorization) is not { } supplied)
        {
            return false;
        }

        var suppliedChars = supplied.AsSpan();
        var expected = MemoryMarshal.AsBytes(suppliedChars);
        foreach (var credential in credentials.Where(IsNamedCredential))
        {
            var actualChars = credential.AsSpan();
            var actual = MemoryMarshal.AsBytes(actualChars);
            if (CryptographicOperations.FixedTimeEquals(expected, actual))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Identifies the wire credential that proves anonymous HTTP traffic.
    /// </summary>
    public static bool AnonymousHttp(string identity) => string.Equals(identity, _anonymousHttpIdentity, StringComparison.Ordinal);

    /// <summary>
    /// Checks the active credential and bearer requirements of an HTTP request.
    /// </summary>
    public static IReadOnlySet<string> NamedHttpIdentities(IReadOnlyList<string> credentials) =>
        credentials.Where(IsNamedCredential).Select(HttpIdentity).Where(identity => identity.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Checks the active credential and bearer requirements of an HTTP request.
    /// </summary>
    public static bool ValidHttpIdentity(
        IReadOnlySet<string> identities,
        IReadOnlySet<string> bearerIds,
        string authorization,
        string identity)
    {
        if (!identities.Contains(identity))
        {
            return false;
        }

        return authorization.Length == 0 ? !bearerIds.Contains(identity) : MatchesHttpBearer(authorization, identity);
    }

    private static string? ReadBearer(string authorization) =>
        authorization.Length is > 7 and <= 263 && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? authorization[7..] : null;

    /// <summary>
    /// Identifies an HTTP transport credential.
    /// </summary>
    public static string HttpIdentity(string credential) => credential.Length == 36 && Guid.TryParseExact(credential, "D", out var id) && id != Guid.Empty
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("amneziageo.http-get.id.v2\0" + id.ToString("D")))).ToLowerInvariant() : string.Empty;

    /// <summary>
    /// Checks the HTTP authorization header.
    /// </summary>
    public static bool AllowsHttp(bool anonymous, IReadOnlyList<string> bearerIds, string authorization, string identity)
    {
        if (anonymous)
        {
            return true;
        }

        if (authorization.Length == 0)
        {
            return !bearerIds.Contains(identity, StringComparer.Ordinal);
        }

        return MatchesHttpBearer(authorization, identity);
    }

    private static bool MatchesHttpBearer(string authorization, string identity)
    {
        if (ReadBearer(authorization) is not { } supplied)
        {
            return false;
        }

        var expected = HttpIdentity(supplied);
        return expected.Length > 0 && string.Equals(expected, identity, StringComparison.Ordinal);
    }
}
