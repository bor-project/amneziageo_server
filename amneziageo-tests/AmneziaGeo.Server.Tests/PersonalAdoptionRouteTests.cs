using System.Net;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Dns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdoptedAwgUsesOwnerRoutesBeforeFirstBindingAndAfterReapproval(bool onDemand)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var resolver = bench.Services.GetRequiredService<DnsState>();
        var settings = DnsDefaults.Settings with { IsEnabled = true };
        resolver.Took(settings);
        resolver.Need(true);
        resolver.Started(["10.8.0.1"], DateTimeOffset.UnixEpoch);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var device = await ReserveDeviceAsync(bench, owner.Id, "One", ct).ConfigureAwait(false);
        var first = await CreateRouteTemplateAsync(bench, "First", "192.0.2.0/24", ct, true).ConfigureAwait(false);
        var next = await CreateRouteTemplateAsync(bench, "Second", "198.51.100.0/24", ct).ConfigureAwait(false);
        await ChangeTemplateAsync(first, onDemand).ConfigureAwait(false);
        var untouched = ClientDefaults.Fresh(pair.Peer.ConfigId, "Independent");
        var added = await bench.Clients.AddAsync(untouched, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var standalone = added.Record!;
        bench.Db.ChangeTracker.Clear();
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var draft = new AdoptionRequest([pair.Draft.Profiles[0]], owner.Id, DeviceId: device.Id);
        var review = await service.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = review.Confirmation };
        await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        await CheckPeerAsync(first).ConfigureAwait(false);

        var hardware = new string('b', 48);
        var reader = new Reader(bench, owner.SubscriptionId, device.Token, hardware);
        var initial = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var adopted = Assert.Single(initial.Manifest.Items);
        await CheckRoutesAsync("192.0.2.0/24", onDemand, true).ConfigureAwait(false);
        await ChangeTemplateAsync(next, !onDemand).ConfigureAwait(false);
        await CheckPeerAsync(next).ConfigureAwait(false);
        await CheckRoutesAsync("198.51.100.0/24", !onDemand, false).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, device.Id, false, ct).ConfigureAwait(false);
        await manager.SetDeviceAsync(owner.Id, device.Id, true, ct).ConfigureAwait(false);
        await CheckRoutesAsync("198.51.100.0/24", !onDemand, false).ConfigureAwait(false);
        var other = await bench.Clients.FindAsync(standalone.Id, ct).ConfigureAwait(false);
        Assert.NotNull(other);
        Assert.Null(other.TemplateId);
        Assert.Equal(standalone.SubscriptionId, other.SubscriptionId);
        var access = await bench.Clients.HelloAccessAsync(other, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Independent, access);

        async Task ChangeTemplateAsync(long id, bool compact)
        {
            using var scope = bench.Scopes.CreateScope();
            var panel = scope.ServiceProvider.GetRequiredService<PersonalPanelReader>();
            var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
            var state = await panel.ListAsync(string.Empty, ct).ConfigureAwait(false);
            var active = Assert.Single(state.Owners);
            var edit = OwnerEdit(active) with { TemplateId = id, RoutesOnDemand = compact };
            var preview = await editor.PreviewAsync(edit, ct).ConfigureAwait(false);
            var input = edit with { Confirmation = preview.Confirmation };
            await editor.ApplyAsync(input, ct).ConfigureAwait(false);
        }

        async Task CheckPeerAsync(long template)
        {
            var client = await bench.Clients.FindByKeyAsync(pair.Peer.PublicKey, ct).ConfigureAwait(false);
            Assert.NotNull(client);
            Assert.Equal(template, client.TemplateId);
            Assert.Equal(pair.Peer.Id, client.Id);
            Assert.Equal(pair.Peer.Address, client.Address);
            var book = bench.Services.GetRequiredService<StandInBook>();
            var host = client.Address[0].Split('/')[0];
            var address = IPAddress.Parse(host);
            var matcher = book.For(address);
            var enabled = matcher is not null;
            var expected = template == first;
            Assert.Equal(expected, enabled);
            Assert.Equal(pair.Peer.DailyLimit, client.DailyLimit);
            Assert.Empty(client.SubscriptionId);
            var access = await bench.Clients.HelloAccessAsync(client, ct).ConfigureAwait(false);
            Assert.Equal(ClientHelloAccess.Personal, access);
        }

        async Task CheckRoutesAsync(string range, bool compact, bool fake)
        {
            var index = await reader.IndexAsync(ct).ConfigureAwait(false);
            var item = Assert.Single(index.Manifest.Items);
            Assert.Equal(adopted.Id, item.Id);
            Assert.Equal("ready", item.State);
            var file = await reader.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(200, file.Status);
            var text = UnpackRoutes(file.Body);
            var metadata = item.Routes;
            Assert.NotNull(metadata);
            if (compact)
            {
                Assert.Equal("hello", metadata.Source);
                Assert.Null(metadata.Addresses);
                Assert.Contains("# ag-routes: hello", text, StringComparison.Ordinal);
                Assert.DoesNotContain("AllowedIPs =", text, StringComparison.Ordinal);
                var path = RoutePath(item);
                var response = await reader.SendAsync(ct, path).ConfigureAwait(false);
                Assert.Equal(200, response.Status);
                var routes = JsonSerializer.Deserialize<ProfileRoutes>(response.Body, FederationProtocol.Json);
                Assert.NotNull(routes);
                Assert.Equal(metadata.Revision, routes.Revision);
                Assert.Contains(range, routes.Addresses!);
                Assert.Equal(fake, routes.FakeDns);
            }
            else
            {
                Assert.Equal("inline", metadata.Source);
                Assert.Contains(range, metadata.Addresses!);
                Assert.Equal(fake, metadata.FakeDns);
                var hasPool = text.Contains(TemplateDefaults.StandIns, StringComparison.Ordinal);
                Assert.Equal(fake, hasPool);
                Assert.Contains(range, text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task AdoptedAwgWithDefaultOwnerRecoversStaleTemplateOnStartup()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var db = bench.Db;
        var legacy = await CreateRouteTemplateAsync(bench, "Legacy", "198.51.100.0/24", ct).ConfigureAwait(false);
        var input = pair.Peer with { TemplateId = legacy };
        var changed = await bench.Clients.ChangeAsync(input.Id, input, ct).ConfigureAwait(false);
        Assert.True(changed.IsOk, changed.Message);
        var other = ClientDefaults.Fresh(input.ConfigId, "Independent") with { TemplateId = legacy };
        var added = await bench.Clients.AddAsync(other, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);

        db.ChangeTracker.Clear();
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var draft = pair.Draft with { Profiles = [pair.Draft.Profiles[0]] };
        var review = await service.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = review.Confirmation };
        await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        var current = await bench.Clients.FindAsync(input.Id, ct).ConfigureAwait(false);
        Assert.NotNull(current);
        Assert.Null(current.TemplateId);
        var before = await db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        await db.Clients.Where(row => row.Id == input.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.TemplateId, legacy), ct).ConfigureAwait(false);

        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await ServerDatabase.PrepareAsync(bench.Services, ct).ConfigureAwait(false);
        var pending = await manager.ResumeAsync(ct).ConfigureAwait(false);
        Assert.False(pending);
        var restored = await bench.Clients.FindByKeyAsync(pair.Peer.PublicKey, ct).ConfigureAwait(false);
        Assert.NotNull(restored);
        Assert.Null(restored.TemplateId);
        Assert.Equal(input.Id, restored.Id);
        Assert.Equal(input.Address, restored.Address);
        var untouched = await bench.Clients.FindAsync(added.Record!.Id, ct).ConfigureAwait(false);
        Assert.NotNull(untouched);
        Assert.Equal(legacy, untouched.TemplateId);
        var after = await db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(before.BindingId, after.BindingId);
        Assert.Equal(before.Generation, after.Generation);
        Assert.Equal(before.Id, after.Id);
        var permission = await bench.Clients.HelloAccessAsync(restored, ct).ConfigureAwait(false);
        Assert.Equal(ClientHelloAccess.Personal, permission);
    }

    private static async Task<long> CreateRouteTemplateAsync(
        Bench bench,
        string name,
        string range,
        CancellationToken ct,
        bool fake = false)
    {
        var template = new ClientTemplate
        {
            Name = name,
            AllowedIps = [range],
            StandIns = fake,
            Entries = fake ? ["domain:example.test"] : []
        };
        var created = await bench.Templates.AddAsync(template, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        return created.Record!.Id;
    }
}
