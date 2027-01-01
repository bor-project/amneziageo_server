using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalProtocolViewsHaveIndependentSignaturesAndOneInstalledDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var enrolled = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, enrolled.Manifest.Device, true, ct).ConfigureAwait(false);
        var mixed = await reader.IndexAsync(ct).ConfigureAwait(false);
        var awg = await reader.IndexAsync(ct, protocol: AccessProtocol.Awg).ConfigureAwait(false);
        var xray = await reader.IndexAsync(ct, protocol: AccessProtocol.Xray).ConfigureAwait(false);

        Assert.Null(mixed.Manifest.Protocol);
        Assert.Equal(2, mixed.Manifest.Items.Count);
        Assert.Equal(mixed.Manifest.Device, awg.Manifest.Device);
        Assert.Equal(mixed.Manifest.Device, xray.Manifest.Device);
        Assert.Equal(mixed.Manifest.Subscription, awg.Manifest.Subscription);
        Assert.Equal(mixed.Manifest.Subscription, xray.Manifest.Subscription);
        Assert.Equal("awg", awg.Manifest.Protocol);
        Assert.Equal("xray", xray.Manifest.Protocol);
        var first = Assert.Single(awg.Manifest.Items);
        var second = Assert.Single(xray.Manifest.Items);
        Assert.Equal("awg", first.Protocol);
        Assert.Equal("xray", second.Protocol);
        Assert.NotNull(first.Url);
        Assert.NotNull(second.Url);
        Assert.EndsWith("?format=mixed&protocol=awg", first.Url);
        Assert.EndsWith("?format=mixed&protocol=xray", second.Url);
        Assert.NotEqual(awg.Tag, xray.Tag);

        var wrongConfirm = await reader.ConfirmAsync(awg, ct, AccessProtocol.Xray).ConfigureAwait(false);
        Assert.Equal(412, wrongConfirm.Status);
        var goodAwg = await reader.ConfirmAsync(awg, ct, AccessProtocol.Awg).ConfigureAwait(false);
        var goodXray = await reader.ConfirmAsync(xray, ct, AccessProtocol.Xray).ConfigureAwait(false);
        Assert.Equal(204, goodAwg.Status);
        Assert.Equal(204, goodXray.Status);
        var url = first.Url.Replace("protocol=awg", "protocol=xray", StringComparison.Ordinal);
        var wrongFile = await reader.SendAsync(ct, url).ConfigureAwait(false);
        var goodFile = await reader.SendAsync(ct, first.Url).ConfigureAwait(false);
        Assert.Equal(404, wrongFile.Status);
        Assert.Equal(200, goodFile.Status);

        var againAwg = await reader.IndexAsync(ct, protocol: AccessProtocol.Awg).ConfigureAwait(false);
        var againXray = await reader.IndexAsync(ct, protocol: AccessProtocol.Xray).ConfigureAwait(false);
        var againMixed = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(awg.Tag, againAwg.Tag);
        Assert.Equal(xray.Tag, againXray.Tag);
        Assert.Equal(mixed.Tag, againMixed.Tag);
        var devices = await bench.Db.PersonalDevices.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var device = Assert.Single(devices);
        Assert.Equal(mixed.Manifest.Device, device.Id);
        Assert.NotNull(device.AwgSnapshot);
        Assert.NotNull(device.XraySnapshot);
    }
}
#pragma warning restore xUnit1030
