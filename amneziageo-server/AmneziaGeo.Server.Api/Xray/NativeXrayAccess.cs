using System.Security.Cryptography;
using System.Text;

namespace AmneziaGeo.Server.Api.Xray;

internal static class NativeXrayAccess
{
    private static readonly XraySubscriptionAccess Denied = new(false, null);

    internal static NativeXrayClient? Apply(
        NativeXrayState state,
        NativeXrayClient client,
        XrayClientPolicy policy)
    {
        var limit = policy.LimitHwid ?? client.Policy.LimitHwid ?? 0;
        if (limit < 0)
        {
            return null;
        }

        var ids = policy.HostIds ?? client.Policy.HostIds;
        var assignments = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in ids ?? [])
        {
            if (string.IsNullOrWhiteSpace(id) || assignments.ContainsKey(id))
            {
                return null;
            }
            if (client.HostInbounds is { } saved && saved.TryGetValue(id, out var previous))
            {
                assignments.Add(id, previous);
                continue;
            }
            var owners = state.Inbounds.Where(item => client.InboundIds.Contains(item.Id)
                && item.Fields.PublishedVariants?.Any(variant => variant.Id == id) == true).ToArray();
            if (owners.Length != 1)
            {
                return null;
            }
            assignments.Add(id, owners[0].Id);
        }

        var release = policy.IpLimit == 0 || policy.IpLimit > client.Policy.IpLimit;
        return client with
        {
            Policy = policy with { LimitHwid = limit, HostIds = ids is { Length: > 0 } ? [.. ids] : null },
            HostInbounds = assignments.Count == 0 ? null : assignments,
            DeviceHashes = limit == 0 ? null : client.DeviceHashes?.Take(limit).ToArray(),
            BlockedUntil = release ? 0 : client.BlockedUntil
        };
    }

    internal static XraySubscriptionAccess? Check(
        NativeXrayState state,
        NativeXrayClient client,
        string? device,
        bool register,
        bool preview = false)
    {
        var hosts = AllowedHosts(state, client);
        if (hosts is { Count: 0 })
        {
            return Denied;
        }
        var limit = client.Policy.LimitHwid ?? 0;
        if (limit == 0 || preview && device is null)
        {
            return new XraySubscriptionAccess(true, hosts);
        }
        if (string.IsNullOrWhiteSpace(device))
        {
            return Denied;
        }

        var fingerprint = Fingerprint(client.Credential, device);
        var saved = client.DeviceHashes ?? [];
        if (!saved.Contains(fingerprint, StringComparer.Ordinal))
        {
            if (saved.Length >= limit)
            {
                return Denied;
            }
            if (preview)
            {
                return new XraySubscriptionAccess(true, hosts);
            }
            if (!register)
            {
                return null;
            }
            var index = state.Clients.IndexOf(client);
            state.Clients[index] = client with { DeviceHashes = [.. saved, fingerprint] };
        }
        return new XraySubscriptionAccess(true, hosts);
    }

    internal static string Fingerprint(Guid credential, string device)
    {
        var key = credential.ToByteArray();
        var bytes = Encoding.UTF8.GetBytes(device);
        var hash = HMACSHA256.HashData(key, bytes);
        return Convert.ToHexStringLower(hash);
    }

    internal static bool HasPublication(
        NativeXrayState state,
        NativeXrayClient client,
        NativeXrayInbound inbound)
    {
        var allowed = AllowedHosts(state, client);
        var fields = inbound.Fields;
        var port = fields.PublishedPort ?? fields.Port;
        if (allowed is null && XrayConfigLink.ValidPublication(fields.PublishedHost, port))
        {
            return true;
        }

        return fields.PublishedVariants?.Any(site => !site.Hidden && !site.Disabled
            && site.InboundIds.Contains(inbound.Id) && site.Addresses.Length > 0
            && (allowed is null || allowed.Contains(site.Id))) == true;
    }

    private static HashSet<string>? AllowedHosts(NativeXrayState state, NativeXrayClient client)
    {
        if (client.Policy.HostIds is not { Length: > 0 } ids)
        {
            return null;
        }
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inbound in state.Inbounds)
        {
            if (!inbound.Enabled || inbound.Fields.ExcludeFromSubscription == true || !client.InboundIds.Contains(inbound.Id))
            {
                continue;
            }
            foreach (var host in inbound.Fields.PublishedVariants ?? [])
            {
                if (!host.Hidden && !host.Disabled && ids.Contains(host.Id, StringComparer.Ordinal)
                    && client.HostInbounds?.GetValueOrDefault(host.Id) == inbound.Id)
                {
                    allowed.Add(host.Id);
                }
            }
        }
        return allowed;
    }
}
