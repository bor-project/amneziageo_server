using AmneziaGeo.Server.Api.Xray;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class XrayInterfaceTests
{
    [Fact]
    public async Task PersistsUncertainCreationWithoutExposingTheKeyAndReusesItsIdentity()
    {
        using var bench = new Bench();
        var provider = new Provider();
        var protection = new EphemeralDataProtectionProvider();
        var gate = new XrayInterfaceGate();
        var inbound = new XrayInbound(9, string.Empty, "WIP", "vless", "0.0.0.0", 8443, false, true);
        var firstService = Service();
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();
        var fields = new XrayInterfaceFields("WIP", "0.0.0.0", 8443, "", "/", "auto", "example.test:443",
            ["example.test"], ["0011"], null, "vpn.example.test", 443);
        var request = new XrayInterfaceRequest(id, "create", "fixture", null, fields, null, null, null);
        var preview = await firstService.PreviewAsync(request, ct).ConfigureAwait(true);
        var pending = await firstService.ApplyAsync(request with { Revision = preview.Revision }, ct).ConfigureAwait(true);
        var created = Assert.Single(provider.Attempts);
        var expectedTag = "ag-" + id.ToString("N");
        Assert.Equal(expectedTag, created.Tag);
        Assert.Equal("pending", pending.State);
        var persisted = Assert.Single(bench.Db.XrayInterfaces);
        var key = created.Fields?.PrivateKey;
        Assert.False(string.IsNullOrEmpty(key));
        Assert.DoesNotContain(key!, persisted.PendingOperation!);
        Assert.Null(persisted.InboundId);

        bench.Db.ChangeTracker.Clear();
        var secondService = Service();
        var list = await secondService.ListAsync(true, ct).ConfigureAwait(true);
        var view = Assert.Single(list.Items);
        Assert.Equal("create", view.PendingAction);
        Assert.Null(view.Fields);
        provider.Answer = new XrayChange<XrayInbound>(XrayChangeState.Rejected, Code: "xray-not-configured");
        var unavailable = await secondService.RetryAsync(id, ct).ConfigureAwait(true);
        Assert.Equal("pending", unavailable.State);

        var stored = inbound with { Tag = expectedTag };
        provider.Answer = new XrayChange<XrayInbound>(XrayChangeState.Recorded, stored);
        var completed = await secondService.RetryAsync(id, ct).ConfigureAwait(true);
        Assert.Equal("recorded", completed.State);
        Assert.All(provider.Attempts, attempt =>
        {
            Assert.Equal(created.Id, attempt.Id);
            Assert.Equal(created.Tag, attempt.Tag);
            Assert.Equal(key, attempt.Fields?.PrivateKey);
        });
        var binding = Assert.Single(bench.Db.XrayInterfaces);
        Assert.Equal(stored.Id, binding.InboundId);
        Assert.Equal(fields.PublishedPort, binding.PublishedPort);
        Assert.Null(binding.PendingOperation);

        XrayInterfaceService Service() => new(bench.Db, provider, provider, gate, protection, NullLogger<XrayInterfaceService>.Instance);
    }

    [Theory]
    [InlineData("", "127.0.0.1", true)]
    [InlineData("::", "127.0.0.1", true)]
    [InlineData("::ffff:127.0.0.1", "127.0.0.1", true)]
    [InlineData("0.0.0.0", "::1", false)]
    [InlineData("127.0.0.1", "127.0.0.2", false)]
    public void ComparesListenAddressesWithWildcardsAndIpv4MappedAddresses(string first, string second, bool overlaps) =>
        Assert.Equal(overlaps, XrayInterfaceBuilder.Overlaps(first, second));

    private sealed class Provider : IXrayInterfaceReader, IXrayInterfaceWriter
    {
        internal List<XrayOperation> Attempts { get; } = [];

        internal XrayChange<XrayInbound> Answer { get; set; } = new(XrayChangeState.Unknown, Code: "xray-timeout");

        public Task<XrayInterfaceInventory> ReadInterfacesAsync(bool management, CancellationToken ct)
        {
            var inventory = new XrayInterfaceInventory("fixture", "https://xui.example.test", "running", true, true, []);
            return Task.FromResult(inventory);
        }

        public Task<XrayDependencies> ReadDependenciesAsync(
            XrayInterfaceInventory inventory,
            XrayInterfaceSnapshot inbound,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<XrayChange<XrayInbound>> ApplyInterfaceAsync(XrayOperation operation, CancellationToken ct)
        {
            Attempts.Add(operation);
            return Task.FromResult(Answer);
        }
    }
}
