using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayAdmissionMap
{
    private readonly Dictionary<(string Email, int Inbound), Guid?> _credentials = [];
    private readonly HashSet<(string Email, string Hash)> _claimed = [];

    internal NativeXrayState? TransferSlots(NativeXrayState state)
    {
        var next = default(NativeXrayState);
        if (_claimed.Count == 0)
        {
            return null;
        }
        for (var index = 0; index < state.Clients.Count; index++)
        {
            var client = state.Clients[index];
            if (client.DeviceHashes is not { Length: > 0 } hashes)
            {
                continue;
            }
            var keep = hashes.Where(hash =>
            {
                var slot = (client.Email, hash);
                return !_claimed.Contains(slot);
            }).ToArray();
            if (keep.Length == hashes.Length)
            {
                continue;
            }
            next ??= state.Copy();
            var account = next.Clients[index];
            next.Clients[index] = account with { DeviceHashes = keep.Length == 0 ? null : keep };
        }
        return next;
    }

    internal void Set(
        string email,
        int inbound,
        string? secret)
    {
        var key = (email, inbound);
        _credentials[key] = secret is null ? null : Credential(secret);
    }

    internal Guid? Resolve(NativeXrayClient client, int inbound)
    {
        var key = (client.Email, inbound);
        return _credentials.TryGetValue(key, out var credential) ? credential : client.Credential;
    }

    internal async Task PrepareAsync(
        NativeXrayState before,
        NativeXrayState after,
        IServiceScopeFactory scopes,
        CancellationToken ct)
    {
        var clients = before.Clients.ToDictionary(row => row.Email);
        foreach (var client in after.Clients)
        {
            clients.TryGetValue(client.Email, out var previous);
            foreach (var inbound in client.InboundIds)
            {
                if (previous?.InboundIds.Contains(inbound) == true)
                {
                    continue;
                }

                using var scope = scopes.CreateScope();
                var admission = scope.ServiceProvider.GetService<ProfileAdmission>();
                var id = client.Bindings?.GetValueOrDefault(inbound)?.Id;
                if (admission is not null && await admission.IsNewXrayRestrictedAsync(id, ct).ConfigureAwait(false))
                {
                    Set(client.Email, inbound, null);
                }
                else
                {
                    var key = (client.Email, inbound);
                    _credentials.Remove(key);
                }
            }
        }
    }

    internal static Guid Credential(string secret)
    {
        var data = Convert.FromBase64String(secret);
        if (data.Length != 32)
        {
            throw new XrayFailure("xray-settings");
        }
        var part = data.AsSpan(0, 16);
        return new Guid(part);
    }

    internal static async Task<XrayAdmissionMap> ReadAsync(
        IServiceProvider services,
        CancellationToken ct)
    {
        var result = new XrayAdmissionMap();
        var admission = services.GetService<ProfileAdmission>();
        if (admission is null)
        {
            return result;
        }

        var policies = await admission.ReadAllAsync("xray", ct).ConfigureAwait(false);
        if (policies.Count == 0)
        {
            return result;
        }

        var ids = policies.Keys.Select(Guid.Parse).ToArray();
        var db = services.GetRequiredService<AppDbContext>();
        var query =
            from config in db.XrayConfigurations.AsNoTracking()
            join node in db.XrayInterfaces on config.InterfaceId equals node.Id
            join rule in db.ProfileAdmissions on config.Id equals rule.XrayId into rules
            from rule in rules.DefaultIfEmpty()
            where ids.Contains(config.Id) && node.InboundId != null
            select new { config.Id, config.Client.ProviderEmail, node.InboundId, rule.XrayDeviceHash };
        var rows = await query.ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var id = row.Id.ToString("D");
            var policy = policies[id];
            var secret = policy.Error is null ? policy.Secret : null;
            result.Set(row.ProviderEmail, row.InboundId!.Value, secret);
            if (policy.Bound && secret is not null && row.XrayDeviceHash is { } hash)
            {
                var slot = (row.ProviderEmail, hash);
                result._claimed.Add(slot);
            }
        }
        return result;
    }
}

internal sealed partial class NativeXrayRuntime
{
    private XrayAdmissionMap? _admissions;

    internal async Task ApplyAdmissionAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _admissions = null;
            var state = await CurrentAsync(ct).ConfigureAwait(false);
            if (!_local.Roles.Amnezia || state.Inbounds.Count == 0)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            state = await MeasureAsync(state, now, ct).ConfigureAwait(false);
            if (_admissions!.TransferSlots(state) is { } transferred)
            {
                await PersistAsync(transferred, ct).ConfigureAwait(false);
                state = transferred;
            }
            var body = Build(state, now);
            if (body != _applied || body is not null && !_core.Running)
            {
                _usage = NativeXrayUsage.Empty;
                await _core.RestartAsync(body, ct).ConfigureAwait(false);
                _applied = body;
                _active = Active(state, now);
            }
            _subscriptions?.Published();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not apply Xray connection permissions");
            _admissions = null;
            await StopCoreAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }
}
