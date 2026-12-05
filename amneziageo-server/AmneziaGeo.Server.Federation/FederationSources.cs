namespace AmneziaGeo.Server.Api.Federation;

internal interface IFederationCatalogSource
{
    Task<FederationCatalog[]> ReadAsync(IEnumerable<string> roles, CancellationToken ct);
}

internal interface IFederationAvailability
{
    Task<string[]> ReadAsync(CancellationToken ct);

    async Task<bool> SupportsAsync(FederationRole[] roles, CancellationToken ct)
    {
        var available = await ReadAsync(ct).ConfigureAwait(false);
        return roles.All(one => available.Contains(one.Role, StringComparer.Ordinal));
    }
}
