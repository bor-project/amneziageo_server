using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed class HappSubscriptionTests
{
    private const string Host = "vpn.example.test";
    private const string Link = "vless://11111111-2222-3333-4444-555555555555@vpn.example.test:443?security=reality&type=tcp&sni=vpn.example.test&pbk=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA#Test";
    private static readonly SubscriptionSettings Settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = [Host] };

    [Fact]
    public async Task HappFormatsPublishScopedProfilesAndKeepAStableConditionalRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new TestSource();
        var services = new ServiceCollection();
        services.AddSingleton<ISubscriptionSetSource>(source);
        services.AddSingleton<IHappRoutingSource>(source);
        using var provider = services.BuildServiceProvider();
        var anon = await RequestAsync(provider, "?format=happ", ct).ConfigureAwait(false);
        var text = await RequestAsync(provider, "?format=happ&routing=onadd", ct, "device-a").ConfigureAwait(false);
        Assert.Equal(404, anon.Status);
        Assert.Equal("true", anon.DeviceRequired);
        Assert.Equal(200, text.Status);
        Assert.False(source.Query?.AmneziaGeo);
        var lines = text.Body.Split('\n');
        Assert.Equal(Link, lines[0]);
        Assert.StartsWith("happ://routing/onadd/", lines[1], StringComparison.Ordinal);
        Assert.StartsWith("happ://routing/add/", lines[2], StringComparison.Ordinal);
        var checkedFeed = await RequestAsync(provider, "?format=happ&routing=onadd", ct, "device-a", text.Tag).ConfigureAwait(false);
        Assert.Equal(304, checkedFeed.Status);
        Assert.Empty(checkedFeed.Body);

        var json = await RequestAsync(provider, "?format=happ-json", ct, "device-a").ConfigureAwait(false);
        Assert.Equal(200, json.Status);
        Assert.StartsWith("happ://routing/add/", json.Routing, StringComparison.Ordinal);
        Assert.Equal("json-single-profile", json.Warning);
        using var document = JsonDocument.Parse(json.Body);
        var rules = document.RootElement[0].GetProperty("routing").GetProperty("rules");
        Assert.Equal("block", rules[0].GetProperty("outboundTag").GetString());
        Assert.Equal("direct", rules[1].GetProperty("outboundTag").GetString());
        Assert.Equal("proxy", rules[2].GetProperty("outboundTag").GetString());
        Assert.Equal("127.0.0.53", document.RootElement[0].GetProperty("dns").GetProperty("servers")[0].GetString());

        source.IncludeExtra = true;
        var changed = await RequestAsync(provider, "?format=happ&routing=onadd", ct, "device-a", text.Tag).ConfigureAwait(false);
        Assert.Equal(200, changed.Status);
        Assert.NotEqual(text.Tag, changed.Tag);
    }

    private static async Task<Response> RequestAsync(
        ServiceProvider provider,
        string query,
        CancellationToken ct,
        string? device = null,
        string? revision = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            RequestAborted = ct,
        };
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(Host);
        context.Request.Path = Settings.Prefix + "happ";
        context.Request.QueryString = new QueryString(query);
        context.Request.Headers["X-AmneziaGeo-Client"] = "1";
        if (device is not null)
        {
            context.Request.Headers["X-Hwid"] = device;
        }
        if (revision is not null)
        {
            context.Request.Headers.IfNoneMatch = revision;
        }

        using var output = new MemoryStream();
        context.Response.Body = output;
        var scope = provider.GetRequiredService<IServiceScopeFactory>();
        await SubscriptionAnswer.WriteAsync(context, Settings, scope).ConfigureAwait(false);
        var headers = context.Response.Headers;
        var body = Encoding.UTF8.GetString(output.ToArray());
        return new Response(context.Response.StatusCode, body, headers.ETag, headers["Routing"],
            headers["X-AmneziaGeo-Happ-Warnings"], headers["x-hwid-not-supported"]);
    }

    private sealed record Response(int Status, string Body, string Tag, string Routing, string Warning, string DeviceRequired);

    private sealed class TestSource : ISubscriptionSetSource, IHappRoutingSource
    {
        public XraySubscriptionQuery? Query { get; private set; }
        public bool IncludeExtra { get; set; }
        private static readonly Guid Member = Guid.Parse("64ce8979-2493-4267-822c-8a3d8e750938");

        public Task<SubscriptionSet?> ReadSetAsync(string id, string host, CancellationToken ct) =>
            throw new InvalidOperationException("Missing query");

        public Task<SubscriptionSet?> ReadSetAsync(
            string id,
            string host,
            XraySubscriptionQuery query,
            CancellationToken ct)
        {
            Query = query;
            if (query.Device is null || query.AmneziaGeo)
            {
                query.Deny?.Invoke("device-id-required");
                return Task.FromResult<SubscriptionSet?>(null);
            }

            var member = new XraySubscriptionMember(Member, "Test", [Link]) { RequiresDevice = true };
            var subscription = new XraySubscription([member]);
            var set = new SubscriptionSet(null, subscription);
            return Task.FromResult<SubscriptionSet?>(set);
        }

        public Task<HappRouting?> ReadAsync(
            MixedRoutingSnapshot? routing,
            IReadOnlyList<string> members,
            string scope,
            Uri origin,
            CancellationToken ct)
        {
            Assert.Equal("ordinary/happ", scope);
            Assert.Equal("xray-" + Member, Assert.Single(members));
            Assert.Equal(Host, origin.IdnHost);
            var proxy = IncludeExtra ? new[] { "domain:proxy.example", "domain:changed.example" } : ["domain:proxy.example"];
            var first = new HappProfile("First", "true", "100", proxy, [], [], ["192.0.2.0/24"], ["domain:block.example"], [])
            {
                RemoteDNSIP = "127.0.0.53",
                RemoteDNSType = "DoU",
            };
            var second = first with { Name = "Second", GlobalProxy = "false" };
            var export = new HappRouting([first, second], new HashSet<string>(StringComparer.Ordinal), false);
            return Task.FromResult<HappRouting?>(export);
        }
    }
}
