using System.Globalization;
using AmneziaGeo.Server.Routing.Host;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class AwgAdmission : IAwgAdmission
{
    private readonly IServiceScopeFactory _scopes;

    /// <summary>
    /// ctor
    /// </summary>
    public AwgAdmission(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    public async Task<IReadOnlyDictionary<long, string?>> ReadAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var admission = scope.ServiceProvider.GetRequiredService<ProfileAdmission>();
        var permissions = await admission.ReadAllAsync("awg", ct).ConfigureAwait(false);
        var keys = new Dictionary<long, string?>(permissions.Count);
        foreach (var (member, permission) in permissions)
        {
            var id = long.Parse(member, CultureInfo.InvariantCulture);
            keys[id] = permission.Error is null ? permission.Secret : null;
        }

        return keys;
    }
}
