namespace AmneziaGeo.Server.Api.Xray;

internal sealed record NativeXrayUsage(Dictionary<string, long> Traffic, Dictionary<string, int> Addresses)
{
    internal static readonly NativeXrayUsage Empty = new([], []);

    internal Dictionary<string, string[]>? Online { get; init; }

    internal bool Update(NativeXrayState state, NativeXrayUsage previous, long now)
    {
        var changed = false;
        for (var index = 0; index < state.Clients.Count; index++)
        {
            var client = state.Clients[index];
            var (upload, download, addresses) = Measure(client, previous);
            var blocked = client.BlockedUntil;
            if (client.Policy.IpLimit > 0 && addresses > client.Policy.IpLimit)
            {
                blocked = now + 60_000;
            }
            else if (blocked <= now)
            {
                blocked = 0;
            }
            if (upload == 0 && download == 0 && blocked == client.BlockedUntil)
            {
                continue;
            }

            var policy = client.Policy;
            if (policy.ExpiryTime < 0 && (upload > 0 || download > 0))
            {
                policy = policy with { ExpiryTime = now - policy.ExpiryTime };
            }
            state.Clients[index] = client with
            {
                Policy = policy,
                Upload = Sum(client.Upload, upload),
                Download = Sum(client.Download, download),
                BlockedUntil = blocked
            };
            changed = true;
        }
        return changed;
    }

    private (long Upload, long Download, int Addresses) Measure(NativeXrayClient client, NativeXrayUsage previous)
    {
        if (client.Bindings is not { } bindings)
        {
            var (sent, received) = Count(client.Email, previous);
            return (sent, received, Addresses.GetValueOrDefault(client.Email));
        }

        var upload = 0L;
        var download = 0L;
        var online = client.Policy.IpLimit > 0 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        foreach (var inbound in client.InboundIds)
        {
            var binding = bindings[inbound];
            var email = NativeXrayBinding.EmailFor(binding.Id);
            var (sent, received) = Count(email, previous);
            if (sent > 0 || received > 0)
            {
                upload = Sum(upload, sent);
                download = Sum(download, received);
                bindings[inbound] = binding with
                {
                    Upload = Sum(binding.Upload, sent),
                    Download = Sum(binding.Download, received)
                };
            }
            if (online is not null && Online?.TryGetValue(email, out var addresses) == true)
            {
                online.UnionWith(addresses);
            }
        }
        return (upload, download, online?.Count ?? 0);
    }

    private (long Sent, long Received) Count(string email, NativeXrayUsage previous)
    {
        var prefix = "user>>>" + email + ">>>traffic>>>";
        var uplink = prefix + "uplink";
        var downlink = prefix + "downlink";
        return (Delta(uplink, previous), Delta(downlink, previous));
    }

    private static long Sum(long value, long delta) =>
        value > long.MaxValue - delta ? long.MaxValue : value + delta;

    internal NativeXrayUsage RetainMissing(NativeXrayUsage previous)
    {
        if (previous.Traffic.Count == 0)
        {
            return this;
        }

        var combined = default(Dictionary<string, long>);
        foreach (var (key, value) in previous.Traffic)
        {
            if (!Traffic.TryGetValue(key, out var current) || current < 0)
            {
                combined ??= new Dictionary<string, long>(Traffic, Traffic.Comparer);
                combined[key] = value;
            }
        }
        return combined is null ? this : this with { Traffic = combined };
    }

    private long Delta(string key, NativeXrayUsage previous)
    {
        if (!Traffic.TryGetValue(key, out var current) || current < 0)
        {
            return 0;
        }

        var before = previous.Traffic.GetValueOrDefault(key);
        return current >= before ? current - before : current;
    }
}
