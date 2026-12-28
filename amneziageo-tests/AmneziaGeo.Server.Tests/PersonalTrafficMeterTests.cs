using System.Globalization;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

[Collection("Xray personal devices")]
public sealed class PersonalTrafficMeterTests
{
    [Fact]
    public async Task ReadsLocalAndDelegatedPeersOnceAndIgnoresRemoteIds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var here = await federation.GetIdentityAsync(ct).ConfigureAwait(false);
        var endpoint = ConfigDefaults.Fresh("awg1") with { Address = ["10.8.0.1/24"] };
        var created = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        var config = created.Record!.Id;
        var local = await AddClientAsync("first", "10.8.0.2/32").ConfigureAwait(false);
        var remote = await AddClientAsync("second", "10.8.0.3/32").ConfigureAwait(false);
        var owner = new PersonalOwnerEntity { Name = "home", Revision = 1 };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity { OwnerId = owner.Id, Name = "mobile", HardwareHash = "test", Allowed = true };
        bench.Db.PersonalDevices.Add(device);
        var interfaceId = config.ToString(CultureInfo.InvariantCulture);
        var first = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            ServerId = here,
            Protocol = AccessProtocol.Awg,
            InterfaceId = interfaceId,
            Generation = 1,
            BindingId = local.Id.ToString(CultureInfo.InvariantCulture),
            Allowed = true,
            Provisioned = true
        };
        var second = new DelegatedProfileEntity
        {
            DeviceId = Guid.NewGuid(),
            ServerId = here,
            PeerId = Guid.NewGuid(),
            OriginId = Guid.NewGuid(),
            LinkId = "link",
            Protocol = AccessProtocol.Awg,
            InterfaceId = interfaceId,
            Generation = 3,
            BindingId = remote.Id.ToString(CultureInfo.InvariantCulture),
            Allowed = true,
            Provisioned = true
        };
        var other = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            ServerId = Guid.NewGuid(),
            Protocol = AccessProtocol.Awg,
            InterfaceId = interfaceId,
            Generation = 1,
            BindingId = first.BindingId,
            Allowed = true,
            Provisioned = true
        };
        bench.Db.PersonalProfiles.AddRange(first, other);
        bench.Db.Set<DelegatedProfileEntity>().Add(second);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);

        var fake = bench.Services.GetRequiredService<Kernel>();
        var localPeer = new AwgPeer { PublicKey = local.PublicKey, RxBytes = 115, TxBytes = 319 };
        var otherPeer = new AwgPeer { PublicKey = remote.PublicKey, RxBytes = 0, TxBytes = 0 };
        var network = new AwgDevice { Name = "awg1", Index = 15, Peers = [localPeer, otherPeer] };
        fake.Hold(network);
        var meter = bench.Services.GetRequiredService<ClientMeter>();
        var reader = bench.Services.GetRequiredService<PersonalTrafficMeters>();
        await meter.MeasureAsync(ct).ConfigureAwait(false);
        var initial = await reader.ReadAsync(ct).ConfigureAwait(false);
        var repeated = await reader.ReadAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, initial.Count);
        Assert.Equal(initial, repeated);
        var raw = initial.Single(row => row.ProfileId == first.Id);
        var delegated = initial.Single(row => row.ProfileId == second.Id);
        Assert.Equal(115, raw.Upload);
        Assert.Equal(319, raw.Download);
        Assert.Equal(second.OriginId, delegated.OriginId);
        Assert.Equal(second.PeerId, delegated.PeerId);
        Assert.Equal(0, delegated.Upload);
        Assert.Single(fake.Asked);

        var replaced = new AwgDevice { Name = "awg1", Index = 18, Peers = [localPeer] };
        fake.Hold(replaced);
        await meter.MeasureAsync(ct).ConfigureAwait(false);
        var refreshed = await reader.ReadAsync(ct).ConfigureAwait(false);
        var survivor = Assert.Single(refreshed);
        Assert.Equal(raw.ProfileId, survivor.ProfileId);
        Assert.NotEqual(raw.CounterGeneration, survivor.CounterGeneration);

        async Task<TunnelClient> AddClientAsync(string name, string address)
        {
            var data = ClientDefaults.Fresh(config, name) with { Address = [address] };
            var result = await bench.Clients.AddAsync(data, ct).ConfigureAwait(false);
            return result.Record!;
        }

        static void Register(IServiceCollection services)
        {
            PersonalAwgProvisionerTests.AddHost(services);
            PersonalXrayFixture.AddServices(services);
            services.AddSingleton<ClientMeter>();
            services.AddScoped<PersonalTrafficMeters>();
        }
    }

    [Fact]
    public async Task PersistsTwoBindingsWithoutSplittingOrMultiplyingSharedAccountTraffic()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var first = await PersonalXrayFixture.AddInboundAsync(bench, 8431, ct).ConfigureAwait(false);
        var second = await PersonalXrayFixture.AddInboundAsync(bench, 8432, ct).ConfigureAwait(false);
        var owner = new PersonalOwnerEntity { Name = "home", Revision = 1 };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity { OwnerId = owner.Id, Name = "phone", HardwareHash = "hash", Allowed = true };
        bench.Db.PersonalDevices.Add(device);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var main = Guid.NewGuid();
        var backup = Guid.NewGuid();
        await service.EnsurePersonalAsync(first, main, device.Id, "first", ct, false).ConfigureAwait(false);
        await service.EnsurePersonalAsync(second, backup, device.Id, "second", ct, false).ConfigureAwait(false);
        var store = bench.Services.GetRequiredService<NativeXrayStore>();
        var state = await store.LoadAsync(ct).ConfigureAwait(false);
        var account = Assert.Single(state.Clients);
        var rule = XrayRouteBuilder.Pattern(account.Email);
        var routes = state.Template["routing"]!["rules"]!.AsArray();
        var users = new JsonArray(rule);
        var filter = new JsonObject { ["user"] = users, ["outboundTag"] = "direct" };
        routes.Add(filter);
        var body = state.Build(23311, 0);
        var document = JsonNode.Parse(body!);
        var expanded = document!["routing"]!["rules"]![0]!["user"]!.AsArray();
        Assert.Equal(2, expanded.Count);
        Assert.Single(users);
        var firstName = NativeXrayBinding.EmailFor(main);
        var secondName = NativeXrayBinding.EmailFor(backup);
        var total = new Dictionary<string, long>
        {
            [$"user>>>{firstName}>>>traffic>>>uplink"] = 110,
            [$"user>>>{firstName}>>>traffic>>>downlink"] = 211,
            [$"user>>>{secondName}>>>traffic>>>uplink"] = 15,
            [$"user>>>{secondName}>>>traffic>>>downlink"] = 1100,
            [$"user>>>{account.Email}>>>traffic>>>uplink"] = 9999
        };
        var sample = new NativeXrayUsage(total, []);
        var changed = sample.Update(state, NativeXrayUsage.Empty, 1);
        Assert.True(changed);
        var incomplete = new NativeXrayUsage([], []);
        var hold = incomplete.RetainMissing(sample);
        var duplicate = sample.Update(state, hold, 2);
        Assert.False(duplicate);
        var empty = XrayCounter.Capture(state, incomplete, 3);
        Assert.Empty(empty);
        await store.SaveUsageAsync(state, ct).ConfigureAwait(false);
        var fresh = await store.LoadAsync(ct).ConfigureAwait(false);
        var reloaded = Assert.Single(fresh.Clients);
        Assert.Equal(125, reloaded.Upload);
        Assert.Equal(1311, reloaded.Download);
        var restarted = new Dictionary<string, long> { [$"user>>>{firstName}>>>traffic>>>uplink"] = 25 };
        var reset = new NativeXrayUsage(restarted, []);
        reset.Update(fresh, NativeXrayUsage.Empty, 4);
        var readings = XrayCounter.Capture(fresh, sample, 5);
        Assert.Equal(135, readings[main].Binding.Upload);
        Assert.Equal(211, readings[main].Binding.Download);
        Assert.Equal(15, readings[backup].Binding.Upload);
        Assert.Equal(1100, readings[backup].Binding.Download);

        var limited = fresh.Clients.Single();
        var policy = limited.Policy with { IpLimit = 1 };
        fresh.Clients[0] = limited with { Policy = policy };
        var online = new Dictionary<string, string[]> { [firstName] = ["127.0.0.1"], [secondName] = ["127.0.0.1"] };
        var status = new NativeXrayUsage([], []) { Online = online };
        var blocked = status.Update(fresh, reset, 6);
        Assert.False(blocked);
        online[secondName] = ["127.0.0.2"];
        blocked = status.Update(fresh, reset, 7);
        Assert.True(blocked);
        Assert.Equal(60007, fresh.Clients[0].BlockedUntil);
    }

    [Fact]
    public async Task RestoresPersistedLimitBeforeFirstStartAndRecoversAStoppedCore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: PersonalXrayFixture.AddServices);
        var federation = bench.Services.GetRequiredService<FederationStore>();
        var here = await federation.GetIdentityAsync(ct).ConfigureAwait(false);
        var inbound = await PersonalXrayFixture.AddInboundAsync(bench, 8433, ct).ConfigureAwait(false);
        var owner = new PersonalOwnerEntity { Name = "home", Revision = 1 };
        bench.Db.PersonalOwners.Add(owner);
        var device = new PersonalDeviceEntity { OwnerId = owner.Id, Name = "mobile", HardwareHash = "test", Allowed = true };
        bench.Db.PersonalDevices.Add(device);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var binding = Guid.NewGuid();
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        await service.EnsurePersonalAsync(inbound, binding, device.Id, "first", ct).ConfigureAwait(false);
        var profile = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            ServerId = here,
            Protocol = AccessProtocol.Xray,
            InterfaceId = inbound.ToString("D"),
            Generation = 1,
            BindingId = binding.ToString("D"),
            Allowed = true,
            Provisioned = true
        };
        bench.Db.PersonalProfiles.Add(profile);
        var blocked = new ProfileRate(true, 0, 0);
        var now = DateTimeOffset.UtcNow;
        var day = TrafficHistory.Day(now);
        var slice = new TrafficSlice("profile", day, day, 100, ProfileRate.Unlimited, blocked);
        var plan = new TrafficCommand(1, [slice]);
        var account = TrafficTarget.Describe(profile, owner.Id, device.Name);
        account.Plan = plan.Encode();
        var usage = new ProfileDayEntity { ProfileId = profile.Id, Day = day, Upload = 51, Download = 49 };
        bench.Db.Set<ProfileTrafficEntity>().Add(account);
        bench.Db.Set<ProfileDayEntity>().Add(usage);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var snapshot = await TrafficLimitSnapshot.ReadAsync(bench.Db, now, ct).ConfigureAwait(false);
        Assert.Equal(blocked, snapshot.Xray[binding]);

        var local = bench.Services.GetRequiredService<LocalComponents>();
        var store = bench.Services.GetRequiredService<NativeXrayStore>();
        var core = new RecordingCore();
        await using var release = core.ConfigureAwait(false);
        using var runtime = new NativeXrayRuntime(core, store, local, NullLogger<NativeXrayRuntime>.Instance);
        var change = new XrayChange<string>(XrayChangeState.Recorded, "same");
        var save = await runtime.ChangeAsync(_ => change, ct).ConfigureAwait(false);
        Assert.Equal(XrayChangeState.Recorded, save.State);
        var initial = core.Body;
        var startedWithLimits = initial?.Contains("ag-meter-return", StringComparison.Ordinal) == true;
        Assert.True(startedWithLimits);
        var governor = (IXrayTrafficLimits)runtime;
        await core.DisposeAsync().ConfigureAwait(false);
        Assert.False(core.Running);
        var restored = await governor.ApplyAsync(snapshot.Xray, ct).ConfigureAwait(false);
        Assert.True(restored);
        Assert.True(core.Running);
        Assert.True(initial == core.Body);

        var missing = Guid.NewGuid();
        var unknown = new Dictionary<Guid, ProfileRate> { [missing] = blocked };
        var applied = await governor.ApplyAsync(unknown, ct).ConfigureAwait(false);
        Assert.False(applied);
        Assert.True(initial == core.Body);
        core.FailNext = true;
        var empty = new Dictionary<Guid, ProfileRate>();
        applied = await governor.ApplyAsync(empty, ct).ConfigureAwait(false);
        Assert.False(applied);
        Assert.True(core.Running);
        Assert.True(initial == core.Body);
        applied = await governor.ApplyAsync(empty, ct).ConfigureAwait(false);
        Assert.True(applied);
        var released = core.Body?.Contains("ag-meter-return", StringComparison.Ordinal) == false;
        Assert.True(released);
    }

    private sealed class RecordingCore : IXrayCoreProcess
    {
        internal string? Body { get; private set; }
        internal bool FailNext { get; set; }
        public string State => Running ? "running" : "stopped";
        public bool Running => Body is not null;
        public int Port => 25878;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task ValidateAsync(string config, CancellationToken ct) => Task.CompletedTask;
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) =>
            Task.FromResult(NativeXrayUsage.Empty);

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            if (FailNext)
            {
                FailNext = false;
                Body = null;
                throw new XrayFailure("xray-core-failed");
            }

            Body = config;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Body = null;
            return ValueTask.CompletedTask;
        }
    }
}
