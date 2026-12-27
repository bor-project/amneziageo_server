namespace AmneziaGeo.Server.Api.Xray;

internal sealed record NativeXrayUsage(Dictionary<string, long> Traffic, Dictionary<string, int> Addresses)
{
    internal static readonly NativeXrayUsage Empty = new([], []);

    internal bool Update(NativeXrayState state, NativeXrayUsage previous, long now)
    {
        var changed = false;
        for (var index = 0; index < state.Clients.Count; index++)
        {
            var client = state.Clients[index];
            var prefix = "user>>>" + client.Email + ">>>traffic>>>";
            var upload = Delta(prefix + "uplink", previous);
            var download = Delta(prefix + "downlink", previous);
            var blocked = client.BlockedUntil;
            if (client.Policy.IpLimit > 0 && Addresses.GetValueOrDefault(client.Email) > client.Policy.IpLimit)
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
                Upload = client.Upload + upload,
                Download = client.Download + download,
                BlockedUntil = blocked
            };
            changed = true;
        }
        return changed;
    }

    private long Delta(string key, NativeXrayUsage previous)
    {
        var current = Traffic.GetValueOrDefault(key);
        var before = previous.Traffic.GetValueOrDefault(key);
        return current >= before ? current - before : current;
    }
}
