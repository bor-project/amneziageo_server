using System.Globalization;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

[Collection("Xray personal devices")]
public sealed class PersonalPanelCatalogTests
{
    [Fact]
    public async Task CatalogUsesCanonicalLocalIdsAndQueuesPreviouslyAssignedRemoteTargets()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var draft = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
        var created = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var remote = new PersonalTemplateTargetEntity
        {
            Protocol = AccessProtocol.Awg,
            ServerId = Guid.NewGuid(),
            InterfaceId = "1",
        };
        bench.Db.PersonalTemplateTargets.Add(remote);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var reader = ActivatorUtilities.CreateInstance<PersonalPanelCatalog>(bench.Services);
        var catalog = await reader.ReadAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, catalog.Interfaces.Count);
        Assert.All(catalog.Interfaces, item =>
        {
            Assert.True(item.Local);
            Assert.True(item.Available);
            Assert.Equal(catalog.LocalId, item.ServerId);
            Assert.Equal(draft.Host, item.Server);
        });
        var awg = Assert.Single(catalog.Interfaces, item => item.Protocol == "awg");
        var id = created.Record!.Id.ToString(CultureInfo.InvariantCulture);
        Assert.Equal(id, awg.InterfaceId);
        Assert.Equal(draft.Name, awg.Name);
        Assert.Equal("UDP · 51820", awg.Transport);
        var xray = Assert.Single(catalog.Interfaces, item => item.Protocol == "xray");
        var inboundId = inbound.ToString("D");
        Assert.Equal(inboundId, xray.InterfaceId);
        Assert.Equal("VLESS · XHTTP · 8443", xray.Transport);
        var queued = Assert.Single(catalog.Signals.OfflineServers);
        Assert.Equal(remote.ServerId, queued);
        Assert.Empty(catalog.Signals.ActiveProfiles);

        var disabled = await bench.Configs.SwitchAsync(created.Record.Id, false, ct).ConfigureAwait(false);
        Assert.True(disabled.IsOk, disabled.Message);
        var current = await reader.ReadAsync(ct).ConfigureAwait(false);
        var unavailable = Assert.Single(current.Interfaces, item => item.Protocol == "awg");
        Assert.False(unavailable.Available);
        Assert.Equal(id, unavailable.InterfaceId);
    }

    [Fact]
    public async Task CatalogExcludesForeignAndUnpublishedXrayInbounds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var id = await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayInterfaceService>();
        var inventory = await service.ListAsync(true, ct).ConfigureAwait(false);
        var current = Assert.Single(inventory.Items);
        var hidden = current.Fields! with { ExcludeFromSubscription = true };
        var edit = new XrayInterfaceRequest(id, "edit", current.PanelId, current.InboundId,
            hidden, null, current.Revision, null);
        var review = await service.PreviewAsync(edit, ct).ConfigureAwait(false);
        var save = edit with { Revision = review.Revision };
        var result = await service.ApplyAsync(save, ct).ConfigureAwait(false);
        Assert.Equal("recorded", result.State);
        var other = await PersonalXrayFixture.AddInboundAsync(bench, 9443, ct).ConfigureAwait(false);
        await bench.Db.XrayInterfaces.Where(row => row.Id == other)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.PanelId, "external"), ct)
            .ConfigureAwait(false);
        var reader = ActivatorUtilities.CreateInstance<PersonalPanelCatalog>(bench.Services);
        var catalog = await reader.ReadAsync(ct).ConfigureAwait(false);
        Assert.Empty(catalog.Interfaces);
    }

    [Fact]
    public async Task RemovingVpnComponentHidesBothLocalEngines()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("personal-catalog-");
        try
        {
            using var bench = new Bench(configure: services =>
            {
                PersonalXrayFixture.AddServices(services);
                services.AddSingleton(provider => ActivatorUtilities.CreateInstance<LocalComponents>(provider, folder.FullName));
            });
            var draft = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
            var created = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
            Assert.True(created.IsOk, created.Message);
            await PersonalXrayFixture.AddInboundAsync(bench, 8443, ct).ConfigureAwait(false);
            var components = bench.Services.GetRequiredService<LocalComponents>();
            var removed = components.Roles with { Amnezia = false };
            components.Set(removed);
            var reader = ActivatorUtilities.CreateInstance<PersonalPanelCatalog>(bench.Services);
            var catalog = await reader.ReadAsync(ct).ConfigureAwait(false);
            Assert.Empty(catalog.Interfaces);
            Assert.Contains(catalog.LocalId, catalog.Signals.OfflineServers);
        }
        finally
        {
            var file = Path.Combine(folder.FullName, LocalComponents.FileName);
            File.Delete(file);
            folder.Delete();
        }
    }
}
