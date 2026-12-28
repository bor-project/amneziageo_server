using System.Net;
using AmneziaGeo.Server.Api.Outbounds;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using AmneziaGeo.Server.Routing.Route;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class ProbeTargetTests
{
    [Theory]
    [InlineData("1.1.1.1", ProbeMethod.Dns, "1.1.1.1", 53)]
    [InlineData("192.0.2.1:5353", ProbeMethod.Dns, "192.0.2.1", 5353)]
    [InlineData("2001:db8::1", ProbeMethod.Dns, "2001:db8::1", 53)]
    [InlineData("[2001:db8::1]:5353", ProbeMethod.Dns, "2001:db8::1", 5353)]
    [InlineData("tcp://[2001:db8::2]:65535", ProbeMethod.Tcp, "2001:db8::2", 65535)]
    [InlineData("tcp://192.0.2.1:53", ProbeMethod.Tcp, "192.0.2.1", 53)]
    [InlineData("http://[2001:db8::3]/health", ProbeMethod.Http, "2001:db8::3", 80)]
    [InlineData("https://192.0.2.1/health", ProbeMethod.Https, "192.0.2.1", 443)]
    [InlineData("HTTPS://[2001:db8::4]:8443", ProbeMethod.Https, "2001:db8::4", 8443)]
    public void ReadsIpBasedTargets(
        string value,
        ProbeMethod method,
        string ip,
        int port)
    {
        var parsed = ProbeTarget.Parse(value);
        Assert.NotNull(parsed);
        var address = IPAddress.Parse(ip);
        var expected = new IPEndPoint(address, port);
        Assert.Equal(expected, parsed.Server);
        Assert.Equal(method, parsed.Method);
    }

    [Theory]
    [InlineData("tcp://192.0.2.1")]
    [InlineData("tcp://192.0.2.1:443/")]
    [InlineData("tcp://192.0.2.1:65536")]
    [InlineData("tcp://[2001:db8::1]:0")]
    [InlineData("tcp://2001:db8::1:80")]
    [InlineData("tcp://localhost:80")]
    [InlineData("tcp://127.0.0.1:80")]
    [InlineData("http://0.0.0.0/")]
    [InlineData("https://[::1]:443")]
    [InlineData("http://[fe80::a%2]")]
    [InlineData("http://[::ffff:127.0.0.1]")]
    [InlineData("http://169.254.169.254/")]
    [InlineData("http://224.0.0.1/")]
    [InlineData("https://user:secret@192.0.2.1:443")]
    [InlineData("http://192.0.2.1:80/?access_token=secret")]
    [InlineData("https://192.0.2.1/health#secret")]
    [InlineData("http://192.0.2.1/%0d%0aHost")]
    [InlineData("http://192.0.2.1/../admin")]
    [InlineData("https://example.test/")]
    [InlineData("https://192.0.2.1/12345678901234567890123456789012345678901234567890")]
    [InlineData("ftp://192.0.2.1/")]
    public void RejectsUnsupportedTargetsWithoutEchoingTheInput(string value)
    {
        var outbound = new OutboundConfig { Name = "vpn1", Probe = value, ProbeEvery = 30 };
        var fault = OutboundRules.CheckProbe(outbound);
        Assert.NotNull(fault);
        Assert.Equal("bad-probe", fault.Code);
        Assert.DoesNotContain(value, fault.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://192.0.2.1/Health", "HTTPS://192.0.2.1:443/Health", "b")]
    [InlineData("https://192.0.2.1/Health", "https://192.0.2.1/health", "a")]
    [InlineData("https://192.0.2.1/Health", "http://192.0.2.1:443/Health", "a")]
    [InlineData("tcp://192.0.2.1:53", "192.0.2.1", "a")]
    [InlineData("tcp://192.0.2.1:53", "tcp://192.0.2.1:54", "a")]
    [InlineData("tcp://[2001:db8::1]:80", "tcp://[2001:DB8::1]:80", "b")]
    [InlineData("192.0.2.1:53", "192.0.2.1", "b")]
    public void ComparesOnlyEquivalentTargets(string first, string second, string expected)
    {
        var times = new Dictionary<string, double> { ["a"] = 20, ["b"] = 5 };
        var a = new OutboundConfig { Name = "a", Probe = first };
        var b = new OutboundConfig { Name = "b", Probe = second };
        var members = new[] { a, b };
        var group = new Balancer { Name = "best", Strategy = BalanceStrategy.Best, Members = ["a", "b"] };
        var ways = RouteWays.None with { Latencies = times };
        var comparable = ways.CanCompare(members);
        var comparableExpected = expected == "b";
        Assert.Equal(comparableExpected, comparable);
        var preferred = ways.Preferred(group, members);
        Assert.Equal(expected, preferred.Name);
    }

    [Theory]
    [InlineData("192.0.2.1", ProbeMethod.Dns)]
    [InlineData("tcp://192.0.2.1:443", ProbeMethod.TcpGreeting)]
    [InlineData("http://192.0.2.1/check", ProbeMethod.Http)]
    [InlineData("https://192.0.2.1/check", ProbeMethod.Https)]
    public async Task TracksFailuresRecoveryLatencyAndMethod(string value, ProbeMethod method)
    {
        var ct = TestContext.Current.CancellationToken;
        var outbound = new OutboundConfig
        {
            Name = "vpn1", IsEnabled = true, Kind = OutboundKind.Xray, Mark = 0xa606, Probe = value, ProbeEvery = 60,
        };
        var live = new ProbeLive();
        var link = new Link();
        var runner = new ProbeRunner(link, live, TimeProvider.System, NullLogger<ProbeRunner>.Instance);
        await runner.RunAsync(outbound, ct).ConfigureAwait(false);
        var lost = await runner.RunAsync(outbound, ct).ConfigureAwait(false);
        Assert.True(lost);
        var down = live.Find(outbound);
        Assert.NotNull(down);
        Assert.False(down.IsReached);
        var restored = await runner.RunAsync(outbound, ct).ConfigureAwait(false);
        Assert.True(restored);
        Assert.Equal(method, link.Method);
        var up = live.Find(outbound);
        var state = OutboundAnswers.Probe(up);
        Assert.NotNull(state);
        Assert.True(state.IsReached);
        Assert.NotNull(state.LatencyMilliseconds);
        var due = runner.IsDue(outbound);
        Assert.False(due);
    }

    [Theory]
    [InlineData("tcp://192.0.2.1:25", false)]
    [InlineData("https://192.0.2.1/", true)]
    [InlineData("http://192.0.2.1/", true)]
    [InlineData("192.0.2.1", true)]
    public void BestComparesOnlyEquivalentChecksAcrossTransports(string value, bool comparable)
    {
        var awg = new OutboundConfig { Name = "a", Kind = OutboundKind.Wg, Probe = value };
        var xray = new OutboundConfig { Name = "b", Kind = OutboundKind.Xray, Probe = value };
        var second = xray with { Name = "a" };
        var mixed = new[] { awg, xray };
        var pair = new[] { second, xray };
        var times = new Dictionary<string, double> { ["a"] = 20, ["b"] = 5 };
        var ways = RouteWays.None with { Latencies = times };
        var group = new Balancer { Name = "best", Strategy = BalanceStrategy.Best, Members = ["a", "b"] };
        var same = ways.CanCompare(mixed);
        var choice = ways.Preferred(group, mixed);
        var expected = comparable ? "b" : "a";
        Assert.Equal(comparable, same);
        Assert.Equal(expected, choice.Name);
        var both = ways.Preferred(group, pair);
        Assert.Equal("b", both.Name);
    }

    [Fact]
    public async Task TheFirstSuccessfulXrayProbeRefreshesRoutingOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var outbound = new OutboundConfig
        {
            Name = "vpn1", IsEnabled = true, Kind = OutboundKind.Xray, Mark = 0xa606,
            Probe = "tcp://192.0.2.1:443", ProbeEvery = 30,
        };
        var live = new ProbeLive();
        var link = new Link { Failures = 0 };
        var runner = new ProbeRunner(link, live, TimeProvider.System, NullLogger<ProbeRunner>.Instance);
        var first = await runner.RunAsync(outbound, ct).ConfigureAwait(false);
        var next = await runner.RunAsync(outbound, ct).ConfigureAwait(false);
        Assert.True(first);
        Assert.False(next);
    }

    private sealed class Link : IProbeLink
    {
        private int _attempts;
        public int Failures { get; init; } = 2;
        public ProbeMethod Method { get; private set; }

        public Task<ProbeOutcome> ReachAsync(
            ProbeTarget target,
            uint mark,
            TimeSpan wait,
            CancellationToken ct)
        {
            Assert.Equal(0xa606u, mark);
            Assert.Equal(ProbeDefaults.Wait, wait);
            Method = target.Method;
            var result = ++_attempts <= Failures ? ProbeOutcome.Missed : ProbeOutcome.Reached;
            return Task.FromResult(result);
        }
    }
}
