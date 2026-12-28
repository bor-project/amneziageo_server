using System.Globalization;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Traffic;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalAwgFeedTests
{
    private const string Host = "sub.example.test";

    [Fact]
    public async Task TransactionPublishesOneStableLinkAndTracksEndpointChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var (endpoint, client, profile) = await SeedAsync(bench, ct).ConfigureAwait(false);
        var source = bench.Services.GetRequiredService<PersonalAwgFileSource>();
        var first = await ReadAsync().ConfigureAwait(false);
        Assert.NotNull(first);
        var projection = FederationPublicProfile.FromLink(client.Id, first.Body);
        Assert.NotNull(projection);
        Assert.Equal(client.PublicKey, projection.ClientPublicKey);
        Assert.Equal(endpoint.PublicKey, projection.ServerPublicKey);
        Assert.Equal(client.Address, projection.Addresses);
        Assert.Equal(endpoint.Host, projection.Host);
        var original = ConfigItems.Mark(first.Body);
        var again = await ReadAsync().ConfigureAwait(false);
        Assert.NotNull(again);
        var repeated = ConfigItems.Mark(again.Body);
        Assert.Equal(original, repeated);

        var changed = endpoint with { Host = "2001:db8::1" };
        var saved = await bench.Configs.ChangeAsync(endpoint.Id, changed, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var latest = await ReadAsync().ConfigureAwait(false);
        Assert.NotNull(latest);
        var current = ConfigItems.Mark(latest.Body);
        Assert.NotEqual(original, current);
        var moved = FederationPublicProfile.FromLink(client.Id, latest.Body);
        Assert.NotNull(moved);
        Assert.Equal(client.PublicKey, moved.ClientPublicKey);
        Assert.Equal(changed.Host, moved.Host);

        Task<PersonalFile?> ReadAsync() =>
            bench.Db.AloneAsync(() => source.ReadAsync(profile, Host, ct), ct);
    }

    [Fact]
    public async Task AStaleBindingOrAnotherDeviceCannotReadTheProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var (endpoint, _, stored) = await SeedAsync(bench, ct).ConfigureAwait(false);
        var source = bench.Services.GetRequiredService<PersonalAwgFileSource>();
        var profile = await bench.Db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var other = ClientDefaults.Fresh(endpoint.Id, "other") with { SubscriptionId = string.Empty };
        var created = await bench.Clients.AddAsync(other, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        profile.BindingId = created.Record!.Id.ToString(CultureInfo.InvariantCulture);
        await RefusedAsync().ConfigureAwait(false);
        profile.BindingId = stored.BindingId;
        profile.DeviceId = Guid.NewGuid();
        await RefusedAsync().ConfigureAwait(false);
        profile.DeviceId = stored.DeviceId;
        profile.ServerId = Guid.NewGuid();
        await RefusedAsync().ConfigureAwait(false);
        profile.ServerId = stored.ServerId;
        stored.Generation++;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await RefusedAsync().ConfigureAwait(false);
        profile.Generation = stored.Generation;
        stored.Retiring = true;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        await RefusedAsync().ConfigureAwait(false);

        async Task RefusedAsync()
        {
            var hit = await source.ReadAsync(profile, Host, ct).ConfigureAwait(false);
            Assert.Null(hit);
        }
    }

    [Fact]
    public async Task AnExhaustedOrDisabledPeerStopsProducingFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var (_, client, profile) = await SeedAsync(bench, ct).ConfigureAwait(false);
        var source = bench.Services.GetRequiredService<PersonalAwgFileSource>();
        var ledger = bench.Services.GetRequiredService<TrafficLedger>();
        var usage = new ClientUsage(60, 40);
        var day = new TrafficDay(client.Id, ledger.Day, usage, usage);
        var consumed = new[] { day };
        ledger.Load(consumed);
        var exhausted = await source.ReadAsync(profile, Host, ct).ConfigureAwait(false);
        Assert.Null(exhausted);
        var tomorrow = ledger.Day.AddDays(1);
        ledger.Turn(tomorrow);
        var resumed = await source.ReadAsync(profile, Host, ct).ConfigureAwait(false);
        Assert.NotNull(resumed);

        var disabled = await bench.Clients.SwitchAsync(client.Id, false, ct).ConfigureAwait(false);
        Assert.True(disabled.IsOk, disabled.Message);
        var result = await source.ReadAsync(profile, Host, ct).ConfigureAwait(false);
        Assert.Null(result);
    }

    private static void Services(IServiceCollection services)
    {
        var health = new PanelHealth(string.Empty, "test.db");
        services.AddSingleton(health);
        services.AddSingleton<ClientUpdateState>();
        services.AddSingleton<LocalComponents>();
        services.AddScoped<PersonalAwgFileSource>();
    }

    private static async Task<(ServerConfig Endpoint, TunnelClient Client, PersonalProfileEntity Profile)> SeedAsync(
        Bench bench,
        CancellationToken ct)
    {
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var local = await federation.GetIdentityAsync(ct).ConfigureAwait(false);
        var draft = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
        var added = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var endpoint = added.Record!;
        var peer = ClientDefaults.Fresh(endpoint.Id, "office") with
        {
            SubscriptionId = string.Empty,
            DailyLimit = 100,
            ProxyIds = [],
        };
        var created = await bench.Clients.AddAsync(peer, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var client = created.Record!;
        var owner = new PersonalOwnerEntity { Name = "Office" };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity
        {
            OwnerId = owner.Id,
            HardwareHash = "device-hash",
            InstallationHash = "device-installation",
            Name = "Laptop",
            Allowed = true,
        };
        bench.Db.PersonalDevices.Add(device);
        var profile = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            Protocol = AccessProtocol.Awg,
            InterfaceId = endpoint.Id.ToString(CultureInfo.InvariantCulture),
            BindingId = client.Id.ToString(CultureInfo.InvariantCulture),
            ServerId = local,
            Generation = 1,
            Allowed = true,
            Provisioned = true,
        };
        bench.Db.PersonalProfiles.Add(profile);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        return (endpoint, client, profile);
    }
}
