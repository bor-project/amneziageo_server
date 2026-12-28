using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Outbounds;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Routing.Access;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class BalancePublicationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewAndRefusalLeaveTheActivePathUntilTheNextProbe(bool disable)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new Ticks();
        var reads = 0;
        var logger = NullLogger<ConnectionLoad>.Instance;
        var load = new ConnectionLoad(clock, logger, Read);
        using var bench = new Bench(configure: Register);
        var second = new OutboundConfig { Name = "west", Kind = OutboundKind.Local };
        var added = await bench.Outbounds.AddAsync(second, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var group = new Balancer
        {
            Name = "pool",
            Strategy = BalanceStrategy.LeastLoad,
            Members = ["direct", "west"],
        };
        var saved = await bench.Balancers.AddAsync(group, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var rule = new RouteRule { Name = "route", Outbound = group.Name };
        var entry = await bench.Rules.AddAsync(rule, ct).ConfigureAwait(false);
        Assert.True(entry.IsOk, entry.Message);
        var services = bench.Services;
        var host = services.GetRequiredService<OutboundHost>();
        var outbounds = await bench.Outbounds.ListAsync(ct).ConfigureAwait(false);
        await host.SyncAsync(outbounds, ct).ConfigureAwait(false);
        var applier = services.GetRequiredService<RouteApplier>();
        var watch = services.GetRequiredService<ProbeWatch>();
        var plans = services.GetRequiredService<RoutePlans>();
        var network = services.GetRequiredService<Ledger>();
        var live = services.GetRequiredService<BalanceLive>();
        var events = 0;
        plans.Kept += () => events++;

        await applier.BuildAsync(ct).ConfigureAwait(false);
        Assert.Null(plans.Held);
        Assert.Null(live.Alive);
        await applier.ApplyAsync(ct).ConfigureAwait(false);
        await watch.LookAsync(ct).ConfigureAwait(false);
        var original = plans.Held!;
        var current = live.Alive;
        var count = events;
        var path = Route(original);
        Assert.Equal(0xa601u, path.Mark);
        Assert.Equal(1, reads);
        Assert.NotNull(current);
        Assert.Equal(1, count);

        clock.Seconds = 6;
        if (disable)
        {
            var off = await bench.Balancers.SwitchAsync(saved.Record!.Id, false, ct).ConfigureAwait(false);
            Assert.True(off.IsOk, off.Message);
        }
        var preview = await applier.BuildAsync(ct).ConfigureAwait(false);
        var expected = Route(preview);
        Assert.Equal(disable, expected.IsHeld);
        var previewMark = disable ? 0u : added.Record!.Mark;
        Assert.Equal(previewMark, expected.Mark);
        Assert.Same(original, plans.Held);
        Assert.Same(current, live.Alive);
        Assert.Equal(count, events);

        network.Refuses = "firewall";
        if (disable)
        {
            await applier.SettleAsync(ct).ConfigureAwait(false);
        }
        else
        {
            await watch.LookAsync(ct).ConfigureAwait(false);
        }

        Assert.Same(original, plans.Held);
        Assert.Equal(count, events);
        Assert.True(plans.Retry);
        Assert.Same(current, live.Alive);
        network.Refuses = string.Empty;
        await watch.LookAsync(ct).ConfigureAwait(false);
        var applied = plans.Held!;
        var accepted = Route(applied);
        var published = count + 1;
        Assert.Equal(expected.Mark, accepted.Mark);
        Assert.Equal(disable, accepted.IsHeld);
        Assert.Equal(published, events);
        Assert.False(plans.Retry);
        await watch.LookAsync(ct).ConfigureAwait(false);
        Assert.Same(applied, plans.Held);
        Assert.Equal(published, events);
        if (disable)
        {
            var rules = RouteRuleset.Text(applied);
            Assert.DoesNotContain("chain local_load", rules);
            Assert.Equal(1, reads);
        }

        RouteLeg Route(RoutePlan plan) => Assert.Single(plan.Legs, leg => leg.Rule.Id == entry.Record!.Id);

        IReadOnlyDictionary<uint, int> Read()
        {
            reads++;
            return new Dictionary<uint, int> { [0xa601] = clock.Seconds == 0 ? 0 : 7, [0xa602] = 2 };
        }

        void Register(IServiceCollection services)
        {
            PersonalAwgProvisionerTests.AddHost(services);
            services.AddSingleton(load);
            services.AddSingleton<AccessNames>();
            services.AddSingleton<DnsStandIns>();
            services.AddSingleton<DnsHost>();
            services.AddSingleton<ConfigWatch>();
            services.AddSingleton<ProbeLive>();
            services.AddSingleton<IProbeLink, Link>();
            services.AddSingleton<ProbeRunner>();
            services.AddSingleton<HostChanges>();
            services.AddSingleton<ProbeWatch>();
        }
    }

    private sealed class Link : IProbeLink
    {
        public Task<ProbeOutcome> ReachAsync(
            ProbeTarget target,
            uint mark,
            TimeSpan wait,
            CancellationToken ct) => Task.FromResult(ProbeOutcome.Reached);
    }

    private sealed class Ticks : TimeProvider
    {
        public long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
}
