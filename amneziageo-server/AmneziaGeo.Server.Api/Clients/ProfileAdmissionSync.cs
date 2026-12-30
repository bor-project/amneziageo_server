using System.Globalization;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed class ProfileAdmissionSync
{
    private readonly AppDbContext _db;
    private readonly IServiceProvider _services;
    private readonly ILogger<ProfileAdmissionSync> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public ProfileAdmissionSync(
        AppDbContext db,
        IServiceProvider services,
        ILogger<ProfileAdmissionSync> logger)
    {
        _db = db;
        _services = services;
        _logger = logger;
    }

    internal async Task<bool> ApplyAsync(
        string kind,
        string id,
        CancellationToken ct)
    {
        if (kind == "personal")
        {
            var key = Guid.Parse(id);
            var assignment = await _db.PersonalProfiles.AsNoTracking().Where(row => row.Id == key)
                .Select(row => new { row.Protocol, row.BindingId }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (assignment?.BindingId is null)
            {
                return assignment is not null;
            }

            kind = assignment.Protocol == AccessProtocol.Awg ? "awg" : "xray";
            id = assignment.BindingId;
        }

        var awg = kind == "xray" || await ApplyAwgAsync(kind, id, ct).ConfigureAwait(false);
        if (kind != "awg")
        {
            try
            {
                var runtime = _services.GetRequiredService<NativeXrayRuntime>();
                await runtime.ApplyAdmissionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to apply Xray admission");
                return false;
            }
        }

        return awg;
    }

    private async Task<bool> ApplyAwgAsync(
        string kind,
        string id,
        CancellationToken ct)
    {
        var keeper = _services.GetRequiredService<EndpointKeeper>();
        using var hold = await keeper.HoldAsync(ct).ConfigureAwait(false);
        var configs = _services.GetRequiredService<ConfigStore>();
        var clients = _services.GetRequiredService<ClientStore>();
        var host = _services.GetRequiredService<ClientHost>();
        var members = kind == "awg"
            ? await PeersAsync(clients, id, ct).ConfigureAwait(false)
            : await clients.ListAsync(ct).ConfigureAwait(false);
        var result = members.Count != 0 || kind != "awg";
        foreach (var group in members.GroupBy(client => client.ConfigId))
        {
            var endpoint = await configs.FindAsync(group.Key, ct).ConfigureAwait(false);
            if (endpoint is null)
            {
                result = false;
                continue;
            }

            var peers = group.ToArray();
            var applied = await host.SyncAsync(endpoint, peers, [], ct, allowDisabled: true).ConfigureAwait(false);
            if (!applied.IsDone)
            {
                _logger.LogWarning("Failed to apply AWG admission to {Interface}", endpoint.Name);
                result = false;
            }
        }
        return result;
    }

    private async Task<IReadOnlyList<TunnelClient>> PeersAsync(
        ClientStore clients,
        string id,
        CancellationToken ct)
    {
        var clientId = long.Parse(id, CultureInfo.InvariantCulture);
        var configId = await _db.Clients.AsNoTracking().Where(row => row.Id == clientId)
            .Select(row => (long?)row.ConfigId).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return configId.HasValue ? await clients.ListAsync(configId.Value, ct).ConfigureAwait(false) : [];
    }

    internal static async ValueTask<object?> RefreshAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var services = context.HttpContext.RequestServices;
        var sync = services.GetService<ProfileAdmissionSync>();
        if (sync is null)
        {
            return await next(context).ConfigureAwait(false);
        }

        var ct = context.HttpContext.RequestAborted;
        var active = await sync._db.ProfileAdmissions.AsNoTracking().AnyAsync(ct).ConfigureAwait(false);
        var response = await next(context).ConfigureAwait(false);
        if (!active || response is IStatusCodeHttpResult { StatusCode: >= 400 })
        {
            return response;
        }

        if (await sync.ApplyAsync("template", string.Empty, CancellationToken.None).ConfigureAwait(false))
        {
            return response;
        }

        var fault = PanelFault.ApplyFailed();
        return fault.Result();
    }
}
