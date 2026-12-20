namespace AmneziaGeo.Server.Api.Federation;

internal sealed record GitHubReleaseSource(string Url, bool Stable, bool Beta)
{
    public bool IsDefault { get; init; }
    public bool? Automatic { get; init; }

    internal const string Prefix = "https://github.com/";

    internal static string? Normalize(string? url)
    {
        var value = url?.Trim();
        if (value is null || !value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = value[Prefix.Length..];
        if (path.EndsWith('/'))
        {
            path = path[..^1];
        }

        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^4];
        }

        if (path.Split('/') is not [var owner, var repository]
            || owner.Length is < 1 or > 39 || owner[0] == '-' || owner[^1] == '-'
            || owner.Contains("--", StringComparison.Ordinal)
            || owner.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
            || repository.Length is < 1 or > 100 || repository is "." or ".."
            || repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            || repository.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
        {
            return null;
        }

        return Prefix + path.ToLowerInvariant();
    }
}
