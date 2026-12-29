using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Device;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalTrafficWorkerAppliesMixedLimitsAndRecoversFromXrayFailureWithoutDuplicatingTraffic()
    {
        var ct = TestContext.Current.CancellationToken;
        var core = new MeteredCore();
        await using var release = core.ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        using var bench = new Bench(now: now, configure: Register);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "phone", ct).ConfigureAwait(false);
        var pending = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, pending.Manifest.Device, true, ct).ConfigureAwait(false);
        var index = await reader.IndexAsync(ct).ConfigureAwait(false);
        var phone = new TrafficDevice(reader, index);
        var services = bench.Services;
        var worker = services.GetServices<IHostedService>().OfType<PersonalTrafficWorker>().Single();
        var awg = services.GetRequiredService<ClientMeter>();
        var runtime = services.GetRequiredService<NativeXrayRuntime>();
        var network = services.GetRequiredService<Kernel>();
        var clients = await bench.Clients.ListAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(clients);
        var peer = new AwgPeer { PublicKey = client.PublicKey, RxBytes = 115, TxBytes = 319 };
        var device = new AwgDevice { Name = "awg1", Index = 15, Peers = [peer] };
        network.Hold(device);
        await awg.MeasureAsync(ct).ConfigureAwait(false);

        var db = bench.Db;
        var bindings = await MeterBindings.ListAsync(db, ct).ConfigureAwait(false);
        var xray = Assert.Single(bindings, row => row.ProfileId == phone.Xray);
        var binding = Guid.Parse(xray.BindingId);
        var email = NativeXrayBinding.EmailFor(binding);
        var usage = new Dictionary<string, long>
        {
            [$"user>>>{email}>>>traffic>>>uplink"] = 110,
            [$"user>>>{email}>>>traffic>>>downlink"] = 211
        };
        core.Sample = new NativeXrayUsage(usage, []);
        var unchanged = new XrayChange<string>(XrayChangeState.Unknown);
        await runtime.ChangeAsync(_ => unchanged, ct).ConfigureAwait(false);
        var limits = new TrafficLimits(true, 8_000, 16_000);
        await SetLimitsAsync("0", limits).ConfigureAwait(false);
        core.Refuse = true;
        await worker.CollectAsync(ct).ConfigureAwait(false);
        var failed = await db.Set<ProfileTrafficEntity>().AsNoTracking()
            .ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        Assert.Equal(2, failed.Count);
        Assert.Equal("apply", failed[phone.Xray].Error);
        Assert.Equal(0, failed[phone.Xray].Applied);
        Assert.Empty(failed[phone.Awg].Error);
        Assert.Equal(1, failed[phone.Awg].Applied);
        var grants = await db.Set<TrafficGrantEntity>().AsNoTracking()
            .ToDictionaryAsync(row => row.ProfileId, ct).ConfigureAwait(false);
        Assert.Equal(1, grants[phone.Awg].Acknowledged);
        Assert.Equal(1, grants[phone.Xray].Sequence);
        Assert.Equal(0, grants[phone.Xray].Acknowledged);
        Assert.Empty(grants[phone.Xray].Confirmed);
        var first = await ReadUsageAsync(bench, phone, ct).ConfigureAwait(false);
        Assert.True(first.Complete);
        Assert.Equal(225, first.Total.Upload);
        Assert.Equal(530, first.Total.Download);

        core.Refuse = false;
        await worker.CollectAsync(ct).ConfigureAwait(false);
        Assert.True(core.Limited);
        await CheckPlansAsync(1, true).ConfigureAwait(false);
        var disabled = new TrafficLimits();
        await SetLimitsAsync("1", disabled).ConfigureAwait(false);
        await worker.CollectAsync(ct).ConfigureAwait(false);
        Assert.False(core.Limited);
        await CheckPlansAsync(2, false).ConfigureAwait(false);
        var last = await ReadUsageAsync(bench, phone, ct).ConfigureAwait(false);
        Assert.Equal(first.Total, last.Total);
        Assert.Equal(first.Profiles, last.Profiles);
        Assert.Equal(first.Version, last.Version);

        void Register(IServiceCollection collection)
        {
            collection.AddSingleton<IXrayCoreProcess>(core);
            FeedServices(collection);
            collection.AddSingleton<ClientMeter>();
            collection.AddScoped<PersonalTrafficMeters>();
            collection.AddSingleton<IXrayTrafficLimits>(provider => provider.GetRequiredService<NativeXrayRuntime>());
            collection.AddHostedService<PersonalTrafficWorker>();
        }

        async Task SetLimitsAsync(string stamp, TrafficLimits value)
        {
            var edit = new TrafficEdit("owner", owner.Id, stamp, value);
            await TrafficPanel.SaveAsync(owner.Id, edit, db, bench.Clock, ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
        }

        async Task CheckPlansAsync(long revision, bool limited)
        {
            var accounts = await db.Set<ProfileTrafficEntity>().AsNoTracking()
                .ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
            var grants = await db.Set<TrafficGrantEntity>().AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
            Assert.Equal(2, grants.Length);
            foreach (var grant in grants)
            {
                var account = accounts[grant.ProfileId];
                Assert.Empty(account.Error);
                Assert.Equal(revision, account.Applied);
                Assert.Equal(revision, grant.Sequence);
                Assert.Equal(revision, grant.Acknowledged);
                Assert.Equal(grant.Command, grant.Confirmed);
                Assert.Equal(grant.Command, account.Plan);
                var command = TrafficCommand.Read(account.Plan);
                if (limited)
                {
                    var slice = Assert.Single(command.Slices);
                    Assert.Equal("owner", slice.Scope);
                    Assert.Equal(4_000, slice.Normal.Upload);
                    Assert.Equal(8_000, slice.Normal.Download);
                }
                else
                {
                    Assert.Empty(command.Slices);
                }
            }
        }
    }

    private sealed class MeteredCore : IXrayCoreProcess
    {
        internal NativeXrayUsage Sample { get; set; } = NativeXrayUsage.Empty;
        internal bool Refuse { get; set; }
        internal bool Limited { get; private set; }
        public string State => Running ? "running" : "stopped";
        public bool Running { get; private set; }
        public int Port => 26711;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) =>
            Task.FromResult(Sample);

        public Task ValidateAsync(string config, CancellationToken ct)
        {
            if (Refuse)
            {
                throw new XrayFailure("rejected");
            }
            return Task.CompletedTask;
        }

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            Running = config is not null;
            Limited = config?.Contains("ag-meter-return", StringComparison.Ordinal) == true;
            Sample = NativeXrayUsage.Empty;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Running = false;
            return ValueTask.CompletedTask;
        }
    }
}
