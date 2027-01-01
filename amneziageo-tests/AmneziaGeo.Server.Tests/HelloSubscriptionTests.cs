using System.Text.Json;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public partial class ServiceTests
{
    [Fact]
    public async Task SharedAwgConfigurationKeepsEachReadersMixedRevisionAndLegacyOffer()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = ["vpn.example"] };
        var state = new SubscriptionState { Current = settings };
        using var bench = new Bench(configure: Register);
        var draft = ConfigDefaults.Fresh("office") with { Host = "vpn.example", IsDefault = true };
        var saved = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        var endpoint = saved.Record!;
        var member = ClientDefaults.Fresh(endpoint.Id, "first");
        var added = await bench.Clients.AddAsync(member, ct).ConfigureAwait(false);
        var client = added.Record!;
        foreach (var name in new[] { "tablet", "laptop", "phone" })
        {
            var other = ClientDefaults.Fresh(endpoint.Id, name) with { SubscriptionId = client.SubscriptionId };
            var extra = await bench.Clients.AddAsync(other, ct).ConfigureAwait(false);
            Assert.NotNull(extra.Record);
        }
        var point = Point(endpoint);
        var web = new WebOptions();
        var oldSubscription = new SubscriptionOffer(state, PanelDefaults.Settings, web, bench.Scopes);
        var configs = new ConfigsOffer(state, PanelDefaults.Settings, web, bench.Scopes);
        var features = new IHelloFeature[] { oldSubscription, configs, new DefaultOffer() };
        var speed = new SpeedTickets(bench.Clock);
        var life = Life();
        var options = Options.Create(new JsonOptions());
        var desk = new ServiceDesk(bench.Scopes, speed, features, state, life, options, NullLogger<ServiceDesk>.Instance);
        var shared = PeerToken.Shared(client.PrivateKey, endpoint.PublicKey);

        var legacy = await AskReaderAsync(null).ConfigureAwait(false);
        Assert.False(legacy.Features.TryGetProperty(HelloSubscriptionVersion.Feature, out _));
        Assert.True(legacy.Features.TryGetProperty(FeatureNames.Configs, out _));

        var probe = new HelloSubscriptionProbe(HelloSubscriptionProbe.Mixed);
        var first = await AskReaderAsync(probe).ConfigureAwait(false);
        Assert.True(first.Bytes < legacy.Bytes);
        var initial = Read(first.Features);
        Assert.Equal("changed", initial.State);
        Assert.True(first.Features.TryGetProperty(FeatureNames.Default, out _));
        Assert.Equal(FeatureNames.Configs, Assert.Single(initial.Managed));
        Assert.False(first.Features.TryGetProperty(FeatureNames.Configs, out _));
        var published = await HelloFeedChecks.ReadAsync(bench.Scopes, settings, initial.Url!, ct).ConfigureAwait(false);
        Assert.Equal(200, published.Status);
        var initialETag = $"\"{initial.Revision}\"";
        Assert.Equal(initialETag, published.Tag);
        var current = probe with { Revision = initial.Revision };
        var second = await AskReaderAsync(current).ConfigureAwait(false);
        Assert.Equal("current", Read(second.Features).State);
        var stale = probe with { Revision = new string('0', 32) };
        var older = await AskReaderAsync(stale).ConfigureAwait(false);
        Assert.Equal("changed", Read(older.Features).State);
        Assert.Equal(initial.Revision, Read(older.Features).Revision);
        var firstAgain = await AskReaderAsync(current).ConfigureAwait(false);
        Assert.Equal("current", Read(firstAgain.Features).State);
        var cached = await HelloFeedChecks.ReadAsync(bench.Scopes, settings, initial.Url!, ct, initialETag)
            .ConfigureAwait(false);
        Assert.Equal(304, cached.Status);
        Assert.Equal(0, cached.Bytes);
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"AWG hello with four profiles: legacy {legacy.Bytes} B, compact {first.Bytes} B, current {second.Bytes} B");

        var neighbor = ClientDefaults.Fresh(endpoint.Id, "second") with { SubscriptionId = client.SubscriptionId };
        var another = await bench.Clients.AddAsync(neighbor, ct).ConfigureAwait(false);
        Assert.NotNull(another.Record);
        var updated = await AskReaderAsync(current).ConfigureAwait(false);
        var next = Read(updated.Features);
        Assert.Equal("changed", next.State);
        Assert.NotEqual(initial.Revision, next.Revision);
        var routedProbe = probe with { Routing = SubscriptionAnswer.MixedRoutingVersion };
        var routed = await AskReaderAsync(routedProbe).ConfigureAwait(false);
        var routeStamp = Read(routed.Features);
        Assert.Equal([FeatureNames.Configs, ProfileRoutes.Feature, FeatureNames.Presets], routeStamp.Managed);
        var routedFeed = await HelloFeedChecks.ReadAsync(bench.Scopes, settings, routeStamp.Url!, ct).ConfigureAwait(false);
        Assert.Equal(200, routedFeed.Status);
        Assert.Equal($"\"{routeStamp.Revision}\"", routedFeed.Tag);
        var disabled = settings with { IsEnabled = false };
        state.Current = disabled;
        var noPublication = await AskReaderAsync(current).ConfigureAwait(false);
        Assert.False(noPublication.Features.TryGetProperty(HelloSubscriptionVersion.Feature, out _));
        Assert.True(noPublication.Features.TryGetProperty(FeatureNames.Default, out _));

        void Register(IServiceCollection services)
        {
            services.AddSingleton(state);
            services.AddSingleton(PanelDefaults.Settings);
            var configuration = new ConfigurationBuilder().Build();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddScoped<MixedRoutingSource>();
            services.AddScoped<RoutingCatalogSource>();
            services.AddScoped<HelloSubscriptions>();
            services.AddScoped<ISubscriptionSetSource>(provider => provider.GetRequiredService<SubscriptionFeed>());
        }

        async Task<(JsonElement Features, int Bytes)> AskReaderAsync(HelloSubscriptionProbe? request)
        {
            var token = Token(client.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
            if (request is not null)
            {
                var payload = new { subscriptionSync = request };
                var body = JsonSerializer.SerializeToUtf8Bytes(payload, Web);
                var sealedBody = PeerToken.Seal(shared, token.Nonce!, body, PeerToken.SaysContext);
                token = token with { Says = sealedBody };
            }

            var answer = await AskAsync(desk, point, token, static request => request.Scheme = "https")
                .ConfigureAwait(false);
            Assert.Equal(200, answer.Status);
            var received = Offered(client, endpoint, token, answer);
            return (received, answer.Body.Length);
        }

        static HelloSubscriptionVersion Read(JsonElement features)
        {
            var json = features.GetProperty(HelloSubscriptionVersion.Feature);
            return Assert.IsType<HelloSubscriptionVersion>(json.Deserialize<HelloSubscriptionVersion>(Web));
        }
    }
}

internal static class HelloFeedChecks
{
    internal static async Task<(int Status, string Tag, long Bytes)> ReadAsync(
        IServiceScopeFactory scopes,
        SubscriptionSettings settings,
        string url,
        CancellationToken ct,
        string? known = null)
    {
        var address = new Uri(url);
        var context = new DefaultHttpContext { RequestAborted = ct };
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = address.Scheme;
        context.Request.Host = new HostString(address.Authority);
        context.Request.Path = address.AbsolutePath;
        context.Request.QueryString = new QueryString(address.Query);
        context.Request.Headers.IfNoneMatch = known;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        await SubscriptionAnswer.WriteAsync(context, settings, scopes).ConfigureAwait(false);
        return (context.Response.StatusCode, context.Response.Headers.ETag.ToString(), buffer.Length);
    }
}
#pragma warning restore xUnit1030
