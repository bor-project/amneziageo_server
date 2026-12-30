using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class NativeXraySubscriptionCatalog : IXraySubscriptionCatalog
{
    private readonly AppDbContext _db;
    private readonly NativeXrayRuntime _runtime;
    private readonly ILogger<NativeXraySubscriptionCatalog> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXraySubscriptionCatalog(
        AppDbContext db,
        NativeXrayRuntime runtime,
        ILogger<NativeXraySubscriptionCatalog> logger)
    {
        _db = db;
        _runtime = runtime;
        _logger = logger;
    }

    public async Task<HashSet<string>> AvailableAsync(string[] ids, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var query =
            from profile in PersonalXrayBindings.IndependentConfigurations(_db)
            join binding in _db.XrayInterfaces on profile.InterfaceId equals binding.Id
            where profile.Ready && ids.Contains(profile.Client.SubscriptionId)
                && binding.PanelId == profile.Client.PanelId && binding.InboundId != null
            select new { profile.Client.SubscriptionId, profile.Client.ProviderEmail, binding.PanelId, binding.InboundId, binding.Tag };
        var profiles = await query.ToArrayAsync(ct).ConfigureAwait(false);
        if (profiles.Length == 0 || _runtime.CoreState != "running")
        {
            return result;
        }

        try
        {
            var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
            var inbounds = state.Inbounds.ToDictionary(row => row.Id);
            var clients = state.Clients.ToDictionary(row => row.Email, StringComparer.OrdinalIgnoreCase);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var profile in profiles)
            {
                if (state.PanelId == profile.PanelId && !result.Contains(profile.SubscriptionId)
                    && profile.InboundId is { } id && inbounds.TryGetValue(id, out var inbound)
                    && inbound.Tag == profile.Tag && inbound.Enabled && inbound.Fields.ExcludeFromSubscription != true
                    && clients.TryGetValue(profile.ProviderEmail, out var client) && client.InboundIds.Contains(id)
                    && NativeXrayClients.IsActive(client, now) && NativeXrayAccess.HasPublication(state, client, inbound))
                {
                    result.Add(profile.SubscriptionId);
                }
            }
        }
        catch (XrayFailure ex)
        {
            _logger.LogDebug(ex, "Could not read the Xray subscription catalog");
        }
        return result;
    }
}
