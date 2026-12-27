using AmneziaGeo.Server.Api.Xray;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayAdapterTests
{
    [Fact]
    public void ChargesOnlyNewTrafficAndStartsExpiryOnFirstUse()
    {
        var policy = new XrayClientPolicy(true, -5000, 100, 0, "test");
        var state = Client(policy);
        var usage = new NativeXrayUsage(new()
        {
            ["user>>>a>>>traffic>>>uplink"] = 20,
            ["user>>>a>>>traffic>>>downlink"] = 10
        }, []);
        var updated = usage.Update(state, NativeXrayUsage.Empty, 10000);
        Assert.True(updated);
        var repeated = usage.Update(state, usage, 11000);
        Assert.False(repeated);
        var client = Assert.Single(state.Clients);
        Assert.Equal(15000, client.Policy.ExpiryTime);
        Assert.Equal(20, client.Upload);
        Assert.Equal(10, client.Download);
        var active = NativeXrayClients.IsActive(client, 14999);
        Assert.True(active);
        var expired = NativeXrayClients.IsActive(client, 15000);
        Assert.False(expired);

        var restarted = new NativeXrayUsage(new() { ["user>>>a>>>traffic>>>uplink"] = 70 }, []);
        restarted.Update(state, NativeXrayUsage.Empty, 12000);
        var spent = NativeXrayClients.IsActive(state.Clients[0], 12000);
        Assert.False(spent);
    }

    [Fact]
    public void EnforcesAndReleasesOnlineAddressLimit()
    {
        var policy = new XrayClientPolicy(true, 0, 0, 1, "");
        var state = Client(policy);
        var usage = new NativeXrayUsage([], new() { ["a"] = 2 });
        usage.Update(state, NativeXrayUsage.Empty, 10000);
        var client = Assert.Single(state.Clients);
        var blocked = NativeXrayClients.IsActive(client, 10000);
        Assert.False(blocked);
        var restored = NativeXrayClients.IsActive(client, 70000);
        Assert.True(restored);
    }

    private static NativeXrayState Client(XrayClientPolicy policy)
    {
        var state = new NativeXrayState();
        var id = Guid.NewGuid();
        var bindings = new List<int> { 1 };
        var client = new NativeXrayClient("a", id, policy, bindings);
        state.Clients.Add(client);
        return state;
    }
}
