using System.Security.Cryptography.X509Certificates;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed class SubscriptionViewTests
{
    private const string Family = "family";
    private const string Awg = "https://awg.feed.test:51501/sub/family";
    private const string Xray = "https://panel.feed.test:8443/sub/family?format=xray";
    private const string Mixed = "https://panel.feed.test:8443/sub/family?format=mixed";

    [Fact]
    public async Task UsesEachListenerAndTracksMembershipWithoutRegisteringADevice()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-1);
        var end = now.AddDays(1);
        using var place = new Issuing.Place();
        using var root = Issuing.Root("CN=Subscription views", now);
        using var leaf = Issuing.Leaf(root, "*.feed.test", start, end);
        using var bench = Trusted(place.Root, root, leaf);
        await AddAwgAsync(bench, ct).ConfigureAwait(false);
        var reader = bench.Services.GetRequiredService<SubscriptionViewReader>();
        var request = Request();
        var onlyAwg = await reader.ForAwgAsync(Family, Awg, true, request, ct).ConfigureAwait(false);
        Assert.Equal(Awg, onlyAwg.Awg);
        Assert.Empty(onlyAwg.Xray);
        Assert.Empty(onlyAwg.Mixed);

        var account = await AddXrayAsync(bench, ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var policy = new XrayClientPolicy(true, 0, 0, 0, "test", 1);
        await service.SetPolicyAsync(account, policy, null, ct).ConfigureAwait(false);
        var all = await reader.ForAwgAsync(Family, Awg, true, request, ct).ConfigureAwait(false);
        Assert.Equal(Awg, all.Awg);
        const string xrayLink = Awg + "?format=xray";
        const string mixedLink = Awg + "?format=mixed";
        Assert.Equal(xrayLink, all.Xray);
        Assert.Equal(mixedLink, all.Mixed);

        var ids = new[] { Family, Family, "Family", "" };
        var views = await reader.ForXrayAsync(ids, request, ct).ConfigureAwait(false);
        Assert.Equal(2, views.Count);
        Assert.Equal(SubscriptionViews.Empty, views["Family"]);
        Assert.Equal(Awg, views[Family].Awg);
        Assert.Equal(Xray, views[Family].Xray);
        Assert.Equal(Mixed, views[Family].Mixed);

        var runtime = bench.Services.GetRequiredService<NativeXrayRuntime>();
        var state = await runtime.ReadAsync(ct).ConfigureAwait(false);
        var client = Assert.Single(state.Clients);
        Assert.Null(client.DeviceHashes);
        Assert.Equal(2, client.InboundIds.Count);
        var moved = new XraySubscriptionRequest("other");
        await service.SetSubscriptionAsync(account, moved, true, ct).ConfigureAwait(false);
        var changed = new[] { Family, "other" };
        var split = await reader.ForXrayAsync(changed, request, ct).ConfigureAwait(false);
        Assert.Equal(onlyAwg, split[Family]);
        Assert.Empty(split["other"].Awg);
        Assert.EndsWith("/sub/other?format=xray", split["other"].Xray);
        Assert.Empty(split["other"].Mixed);

        var off = policy with { Enabled = false };
        await service.SetPolicyAsync(account, off, null, ct).ConfigureAwait(false);
        var disabled = await reader.ForXrayAsync(changed, request, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionViews.Empty, disabled["other"]);
    }

    [Fact]
    public async Task InvalidAwgCertificateLeavesMixedAvailableOnlyWhileAwgCanBePublished()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        await AddAwgAsync(bench, ct).ConfigureAwait(false);
        await AddXrayAsync(bench, ct).ConfigureAwait(false);
        var reader = bench.Services.GetRequiredService<SubscriptionViewReader>();
        var request = Request();
        var ids = new[] { Family };
        var both = await reader.ForXrayAsync(ids, request, ct).ConfigureAwait(false);
        Assert.Empty(both[Family].Awg);
        Assert.Equal(Xray, both[Family].Xray);
        Assert.Equal(Mixed, both[Family].Mixed);
        var empty = await reader.ForAwgAsync(Family, "", true, request, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionViews.Empty, empty);
        var refused = await reader.ForAwgAsync(Family, Awg, false, request, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionViews.Empty, refused);

        var client = await bench.Db.Clients.SingleAsync(ct).ConfigureAwait(false);
        client.IsEnabled = false;
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var single = await reader.ForXrayAsync(ids, request, ct).ConfigureAwait(false);
        Assert.Empty(single[Family].Awg);
        Assert.Equal(Xray, single[Family].Xray);
        Assert.Empty(single[Family].Mixed);

        var state = bench.Services.GetRequiredService<SubscriptionState>();
        state.Current = state.Current with { IsEnabled = false };
        var none = await reader.ForXrayAsync(ids, request, ct).ConfigureAwait(false);
        Assert.Empty(none);
        var missing = await reader.ForAwgAsync(Family, Awg, true, request, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionViews.Empty, missing);
    }

    [Fact]
    public async Task DisabledInterfaceOffersOnlyOtherCertifiedListeners()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-1);
        var end = now.AddDays(1);
        using var place = new Issuing.Place();
        using var root = Issuing.Root("CN=Subscription views", now);
        using var leaf = Issuing.Leaf(root, "*.feed.test", start, end);
        using var bench = Trusted(place.Root, root, leaf);
        var request = Request();
        var reader = bench.Services.GetRequiredService<SubscriptionViewReader>();
        var draft = ConfigDefaults.Fresh("old") with
        {
            Address = ["10.9.0.1/24"],
            Host = "old.feed.test",
            ListenPort = 51600,
            IsEnabled = false
        };
        var created = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        var endpoint = Assert.IsType<ServerConfig>(created.Record);
        var peer = ClientDefaults.Fresh(endpoint.Id, "tablet") with
        {
            Address = ["10.9.0.2/32"],
            SubscriptionId = Family
        };
        var saved = await bench.Clients.AddAsync(peer, ct).ConfigureAwait(false);
        Assert.NotNull(saved.Record);
        var panel = bench.Services.GetRequiredService<PanelSettings>();
        var state = bench.Services.GetRequiredService<SubscriptionState>();
        var host = request.Host.Host;
        var original = SubscriptionAnswer.Address(state.Current, panel, true, host, endpoint, Family);
        var none = await reader.ForAwgAsync(Family, original, endpoint.IsEnabled, request, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionViews.Empty, none);

        await AddXrayAsync(bench, ct).ConfigureAwait(false);
        var single = await reader.ForAwgAsync(Family, original, endpoint.IsEnabled, request, ct).ConfigureAwait(false);
        Assert.Empty(single.Awg);
        Assert.Equal(Xray, single.Xray);
        Assert.Empty(single.Mixed);

        await AddAwgAsync(bench, ct).ConfigureAwait(false);
        var fallback = await reader.ForAwgAsync(Family, original, endpoint.IsEnabled, request, ct).ConfigureAwait(false);
        const string backupXray = Awg + "?format=xray";
        const string backupMixed = Awg + "?format=mixed";
        Assert.Equal(Awg, fallback.Awg);
        Assert.Equal(backupXray, fallback.Xray);
        Assert.Equal(backupMixed, fallback.Mixed);

        state.Current = state.Current with { Separate = true };
        var independent = SubscriptionAnswer.Address(state.Current, panel, true, host, endpoint, Family);
        var separate = await reader.ForAwgAsync(Family, independent, endpoint.IsEnabled, request, ct).ConfigureAwait(false);
        var independentMixed = independent + "?format=mixed";
        Assert.Equal(independent, separate.Awg);
        Assert.Equal(independentMixed, separate.Mixed);
    }

    private static Bench Trusted(
        string directory,
        X509Certificate2 root,
        X509Certificate2 leaf)
    {
        var roots = new X509Certificate2Collection(root);
        var verdicts = new CertificateVerdicts(roots: roots);
        var chain = Issuing.Write(directory, leaf);
        var panel = PanelDefaults.Settings with { Certificate = chain };
        return new Bench(configure: services =>
        {
            Register(services);
            services.AddSingleton(panel);
            services.AddSingleton(verdicts);
        });
    }

    private static HttpRequest Request()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("panel.feed.test");
        return context.Request;
    }

    private static void Register(IServiceCollection services)
    {
        PersonalXrayFixture.AddServices(services);
        services.AddSingleton(PanelDefaults.Settings);
        services.AddSingleton<WebOptions>();
        services.AddSingleton<SubscriptionState>();
        services.AddSingleton<CertificateVerdicts>();
        services.AddSingleton<SubscriptionCertificates>();
        services.AddScoped<SubscriptionViewReader>();
        services.AddScoped<IXraySubscriptionCatalog, NativeXraySubscriptionCatalog>();
    }

    private static async Task AddAwgAsync(Bench bench, CancellationToken ct)
    {
        var endpoint = ConfigDefaults.Fresh("awg1") with
        {
            Address = ["10.8.0.1/24"],
            Host = "awg.feed.test",
            ListenPort = 51500,
            ServicesPort = 51501,
            IsEnabled = true
        };
        var created = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        var client = ClientDefaults.Fresh(created.Record!.Id, "phone") with
        {
            Address = ["10.8.0.2/32"],
            SubscriptionId = Family
        };
        var saved = await bench.Clients.AddAsync(client, ct).ConfigureAwait(false);
        Assert.NotNull(saved.Record);
    }

    private static async Task<Guid> AddXrayAsync(Bench bench, CancellationToken ct)
    {
        var first = await PersonalXrayFixture.AddInboundAsync(bench, 4242, ct).ConfigureAwait(false);
        var other = await PersonalXrayFixture.AddInboundAsync(bench, 4243, ct).ConfigureAwait(false);
        var service = bench.Services.GetRequiredService<XrayConfigurationService>();
        var id = Guid.NewGuid();
        var extra = Guid.NewGuid();
        var create = new XrayConfigurationRequest(id, "Client", Family);
        var attach = new XrayConfigurationRequest(extra, null, null, id);
        var created = await service.CreateAsync(first, create, ct).ConfigureAwait(false);
        var attached = await service.CreateAsync(other, attach, ct).ConfigureAwait(false);
        Assert.True(created);
        Assert.True(attached);
        return id;
    }
}

#pragma warning restore xUnit1030
