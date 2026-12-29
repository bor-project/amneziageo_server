using System.Buffers.Text;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task FailedOrOverlappingRoutePassCannotReleaseANewerProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var template = new ClientTemplate
        {
            Name = TemplateDefaults.Name,
            StandIns = true,
            Entries = ["domain:example.test"]
        };
        var saved = await bench.Templates.ChangeDefaultAsync(template, null, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var book = bench.Services.GetRequiredService<StandInBook>();
        await book.RefreshAsync(bench.Services, ct).ConfigureAwait(false);
        var signal = bench.Services.GetRequiredService<XrayRouteSignal>();
        var owner = Guid.NewGuid();
        var profile = Guid.NewGuid();
        await signal.ConfirmProfileAsync(profile, owner, null, DuringCommitAsync).ConfigureAwait(false);
        await signal.ApplyAsync(_ => Task.FromResult(false), ct).ConfigureAwait(false);
        var pending = signal.Pending(profile);
        Assert.True(pending);
        await signal.ApplyAsync(ConfirmAgain, ct).ConfigureAwait(false);
        var blocked = signal.Pending(profile);
        Assert.True(blocked);
        var completion = signal.PublicationAsync(owner);
        Assert.False(completion.IsCompleted);
        await signal.ApplyAsync(_ => Task.FromResult(true), ct).ConfigureAwait(false);
        Assert.True(completion.IsCompletedSuccessfully);
        var remaining = signal.Pending(profile);
        Assert.False(remaining);
        var failure = new DbUpdateConcurrencyException();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () => signal.ConfirmProfileAsync(profile, owner, null, () => Task.FromException(failure))).ConfigureAwait(false);
        var afterRollback = signal.Pending(profile);
        Assert.False(afterRollback);

        async Task DuringCommitAsync()
        {
            await signal.ApplyAsync(_ => Task.FromResult(true), ct).ConfigureAwait(false);
            var held = signal.Pending(profile);
            Assert.True(held);
        }

        async Task<bool> ConfirmAgain(CancellationToken token)
        {
            await signal.ConfirmProfileAsync(profile, owner, null, () => Task.CompletedTask).ConfigureAwait(false);
            return true;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstMixedIndexWaitsForXrayRoutesBeforePublication(bool enabled)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: RouteServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var template = new ClientTemplate
        {
            Name = TemplateDefaults.Name,
            StandIns = true,
            Entries = ["domain:example.test"],
            AllowedIps = ["192.0.2.0/24"]
        };
        var saved = await bench.Templates.ChangeDefaultAsync(template, null, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var book = bench.Services.GetRequiredService<StandInBook>();
        await book.RefreshAsync(bench.Services, ct).ConfigureAwait(false);
        Assert.True(book.Holds);
        var routes = bench.Services.GetRequiredService<XrayRouteService>();
        var preview = await routes.PreviewAsync(enabled, ct).ConfigureAwait(false);
        var apply = new XrayRouteApply(preview.Revision, enabled);
        await routes.ApplyAsync(apply, ct).ConfigureAwait(false);

        var reader = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var signal = bench.Services.GetRequiredService<XrayRouteSignal>();
        var enrolling = reader.IndexAsync(ct, true);
        var limit = TimeSpan.FromSeconds(10);
        var queued = signal.Changes.ReadAsync(ct).AsTask();
        await queued.WaitAsync(limit, ct).ConfigureAwait(false);
        Assert.False(enrolling.IsCompleted);
        var during = await reader.IndexAsync(ct).ConfigureAwait(false);
        var waiting = Assert.Single(during.Manifest.Items, item => item.Protocol == "xray");
        Assert.Equal("pending", waiting.State);
        Assert.Null(waiting.Url);
        var neighbor = Assert.Single(during.Manifest.Items, item => item.Protocol == "awg");
        Assert.Equal("ready", neighbor.State);

        await signal.ApplyAsync(routes.FollowAsync, ct).ConfigureAwait(false);
        var first = await enrolling.ConfigureAwait(false);
        var ready = Assert.Single(first.Manifest.Items, item => item.Protocol == "xray");
        Assert.Equal("ready", ready.State);
        Assert.Equal(enabled, ready.Routes!.FakeDns);
        var file = await reader.SendAsync(ct, ready.Url).ConfigureAwait(false);
        Assert.Equal(200, file.Status);
        var ack = await reader.ConfirmAsync(first, ct).ConfigureAwait(false);
        Assert.Equal(204, ack.Status);
        var repeated = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(first.Tag, repeated.Tag);

        static void RouteServices(IServiceCollection services)
        {
            FeedServices(services);
            services.AddSingleton<IConfiguration, ConfigurationManager>();
            services.AddSingleton<XrayDnsAdapter>();
            services.AddSingleton<XrayStandIns>();
            services.AddSingleton<IXrayRouting, NativeXrayRouting>();
            services.AddScoped<XrayRouteService>();
        }
    }

    [Fact]
    public async Task ProfileRoutesRemainBoundToTheDeviceAndTrackTemplateChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var template = new ClientTemplate
        {
            Name = TemplateDefaults.Name,
            AllowedIps = ["192.0.2.0/24"],
            DnsMode = DnsChoice.Own,
            Dns = ["9.9.9.9"]
        };
        var saved = await bench.Templates.ChangeDefaultAsync(template, null, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var first = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var second = await PreparedReaderAsync(bench, owner, "laptop", ct).ConfigureAwait(false);
        var initial = await first.IndexAsync(ct, true).ConfigureAwait(false);
        var neighbor = await second.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, initial.Manifest.Device, true, ct).ConfigureAwait(false);
        await manager.SetDeviceAsync(owner.Id, neighbor.Manifest.Device, true, ct).ConfigureAwait(false);
        var embedded = await first.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, embedded.Manifest.Items.Count);
        foreach (var item in embedded.Manifest.Items)
        {
            Assert.NotNull(item.Routes);
            Assert.Equal("inline", item.Routes.Source);
            Assert.Contains("192.0.2.0/24", item.Routes.Addresses!);
        }
        var awg = embedded.Manifest.Items.Single(item => item.Protocol == "awg");
        var original = await first.SendAsync(ct, awg.Url).ConfigureAwait(false);
        var text = UnpackRoutes(original.Body);
        Assert.Contains("AllowedIPs = 192.0.2.0/24", text, StringComparison.Ordinal);

        await bench.Db.PersonalOwners.Where(o => o.Id == owner.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.RoutesOnDemand, true), ct).ConfigureAwait(false);
        var compact = await first.IndexAsync(ct).ConfigureAwait(false);
        var again = await first.SendAsync(ct, tag: compact.Tag).ConfigureAwait(false);
        Assert.Equal(304, again.Status);
        foreach (var item in compact.Manifest.Items)
        {
            Assert.NotNull(item.Routes);
            Assert.Equal("hello", item.Routes.Source);
            Assert.Null(item.Routes.Addresses);
            var prior = embedded.Manifest.Items.Single(i => i.Id == item.Id);
            var url = RoutePath(item);
            var response = await first.SendAsync(ct, url).ConfigureAwait(false);
            Assert.Equal(200, response.Status);
            var tag = $"\"{item.Routes.Revision}\"";
            Assert.Equal(tag, response.Tag);
            var routes = JsonSerializer.Deserialize<ProfileRoutes>(response.Body, FederationProtocol.Json);
            Assert.NotNull(routes);
            Assert.Equal(item.Routes.Revision, routes.Revision);
            Assert.Equal(item.Routes.Updated, routes.Updated);
            Assert.Equal(prior.Routes!.Addresses, routes.Addresses);
            Assert.Equal(prior.Routes.Dns, routes.Dns);
            var denied = await second.SendAsync(ct, url).ConfigureAwait(false);
            Assert.Equal(404, denied.Status);
            var file = await first.SendAsync(ct, item.Url).ConfigureAwait(false);
            if (item.Protocol == "awg")
            {
                var deferred = UnpackRoutes(file.Body);
                Assert.Contains("# ag-routes: hello", deferred, StringComparison.Ordinal);
                Assert.DoesNotContain("AllowedIPs =", deferred, StringComparison.Ordinal);
                Assert.DoesNotContain("192.0.2.0/24", deferred, StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal(prior.Revision, item.Revision);
            }
        }

        var edit = template with { AllowedIps = ["203.0.113.0/24"] };
        var update = await bench.Templates.ChangeDefaultAsync(edit, null, ct).ConfigureAwait(false);
        Assert.True(update.IsOk, update.Message);
        var current = await first.IndexAsync(ct).ConfigureAwait(false);
        var other = await second.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, other.Manifest.Items.Count);
        foreach (var item in current.Manifest.Items)
        {
            var old = compact.Manifest.Items.Single(entry => entry.Protocol == item.Protocol);
            var another = other.Manifest.Items.Single(entry => entry.Protocol == item.Protocol);
            Assert.NotEqual(item.Id, another.Id);
            Assert.Equal(item.Revision, old.Revision);
            Assert.NotEqual(old.Routes!.Revision, item.Routes!.Revision);
            Assert.True(item.Routes.Updated > old.Routes.Updated);
            Assert.Equal(item.Routes.Revision, another.Routes!.Revision);
            var expired = RoutePath(old);
            var stale = await first.SendAsync(ct, expired).ConfigureAwait(false);
            Assert.Equal(412, stale.Status);
        }

        await manager.SetDeviceAsync(owner.Id, initial.Manifest.Device, false, ct).ConfigureAwait(false);
        var withdrawn = RoutePath(current.Manifest.Items[0]);
        var forbidden = await first.SendAsync(ct, withdrawn).ConfigureAwait(false);
        Assert.Equal(404, forbidden.Status);
        var surviving = RoutePath(other.Manifest.Items[0]);
        var allowed = await second.SendAsync(ct, surviving).ConfigureAwait(false);
        Assert.Equal(200, allowed.Status);
    }

    [Fact]
    public async Task ProfileRoutesKeepDelegatedNetworkDetailsSeparateFromTheTemplate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var delivery = new PersonalRouteDelivery(bench.Db, null, bench.Clock);
        var template = new ClientTemplate { Name = TemplateDefaults.Name, AllowedIps = ["203.0.113.0/24"] };
        var issuerId = Guid.NewGuid();
        var issuer = new PersonalPublisher(issuerId, "example.test", "/sub", []) { Template = template };
        var profile = new PersonalProfileEntity
        {
            Id = Guid.NewGuid(),
            Protocol = AccessProtocol.Awg,
            ServerId = Guid.NewGuid(),
            InterfaceId = "1"
        };
        var endpoint = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
        var member = ClientDefaults.Fresh(endpoint.Id, "first");
        var link = ClientLink.Link(endpoint, member);
        var legacy = new PersonalFile("device", link);
        var old = await delivery.ApplyAsync(issuer, profile, legacy, ct).ConfigureAwait(false);
        Assert.Same(legacy, old);
        var delegated = new RouteSet(["192.0.2.0/24"], ["10.9.0.1"], ["198.19.0.0/16"]);
        var file = legacy with { Network = delegated };
        var merged = await delivery.ApplyAsync(issuer, profile, file, ct).ConfigureAwait(false);
        Assert.NotNull(merged);
        var text = UnpackRoutes(merged.Body);
        Assert.Contains("203.0.113.0/24", text, StringComparison.Ordinal);
        Assert.Contains("10.9.0.1/32", text, StringComparison.Ordinal);
        Assert.Contains("198.19.0.0/16", text, StringComparison.Ordinal);
        Assert.True(merged.Routes!.FakeDns);
        var unavailable = await delivery.ApplyAsync(issuer, profile, legacy, ct).ConfigureAwait(false);
        Assert.Null(unavailable);
        var deferred = issuer with { OnDemand = true };
        var required = await delivery.ApplyAsync(deferred, profile, legacy, ct).ConfigureAwait(false);
        Assert.Null(required);
        var response = await delivery.ApplyAsync(deferred, profile, file, ct).ConfigureAwait(false);
        Assert.NotNull(response);
        Assert.Equal(merged.Routes.Addresses, response.Routes!.Addresses);
        var marked = UnpackRoutes(response.Body);
        Assert.Contains("# ag-routes: hello", marked, StringComparison.Ordinal);
        Assert.DoesNotContain("AllowedIPs =", marked, StringComparison.Ordinal);
        profile.Protocol = AccessProtocol.Xray;
        profile.Id = Guid.NewGuid();
        var xray = await delivery.ApplyAsync(issuer, profile, file, ct).ConfigureAwait(false);
        Assert.NotNull(xray);
        Assert.False(xray.Routes!.FakeDns);
        Assert.Equal(template.AllowedIps, xray.Routes.Addresses);
    }

    [Fact]
    public void ProfileRoutesSupportLongGenerationsAndCompactLargeSets()
    {
        var id = Guid.NewGuid();
        var profile = Guid.NewGuid();
        var digest = new string('a', 64);
        var settings = SubscriptionDefaults.Settings;
        var root = SubscriptionAnswer.PersonalRoot(settings, id);
        var path = new PathString($"{root}/{profile:D}/{long.MaxValue}/{digest}/routes");
        var supported = SubscriptionAnswer.IsPersonal(path, settings);
        Assert.True(supported);
        var addresses = Enumerable.Range(1, 4096).Select(i => $"2001:db8::{i:x}/128").ToArray();
        var now = DateTimeOffset.UtcNow;
        var full = new ProfileRoutes("ready", "inline", now, digest, addresses, [], false, []);
        var compact = PersonalRouteDelivery.Manifest(full);
        Assert.NotNull(compact);
        Assert.Null(compact.Addresses);
        Assert.Equal(full.Updated, compact.Updated);
        Assert.Equal(full.Revision, compact.Revision);
    }

    private static string RoutePath(PersonalItem item)
    {
        var previous = $"{item.Revision}?format=mixed";
        var next = $"{item.Routes!.Revision}/routes?format=mixed";
        return item.Url!.Replace(previous, next, StringComparison.Ordinal);
    }

    private static string UnpackRoutes(string link)
    {
        var payload = link.AsSpan(6);
        var bytes = Base64Url.DecodeFromChars(payload);
        var length = bytes.Length - 4;
        using var stream = new MemoryStream(bytes, 4, length);
        using var compressed = new ZLibStream(stream, CompressionMode.Decompress);
        using var document = JsonDocument.Parse(compressed);
        var container = document.RootElement.GetProperty("containers")[0];
        var key = container.TryGetProperty("awg", out _) ? "awg" : "wireguard";
        var last = container.GetProperty(key).GetProperty("last_config").GetString();
        return last!;
    }

    [Fact]
    public async Task ProfileRouteClockOnlyAdvancesOnContentChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var versions = new ProfileRouteVersions(bench.Db, bench.Clock);
        var inputs = new RouteSet(["192.0.2.0/24", "10.0.0.1/32"], ["10.0.0.1"], []);
        var first = await ProfileRoutes.PublishAsync(versions, "one", inputs, true, ct).ConfigureAwait(false);
        var other = await ProfileRoutes.PublishAsync(versions, "two", inputs, true, ct).ConfigureAwait(false);
        var restart = new ProfileRouteVersions(bench.Db, bench.Clock);
        var reordered = inputs with { Addresses = ["10.0.0.1/32", "192.0.2.0/24", "10.0.0.1/32"] };
        var repeated = await ProfileRoutes.PublishAsync(restart, "one", reordered, true, ct).ConfigureAwait(false);
        Assert.Equal(first, repeated);
        var changed = inputs with { Dns = ["10.0.0.2"] };
        var edited = await ProfileRoutes.PublishAsync(versions, "one", changed, true, ct).ConfigureAwait(false);
        Assert.True(edited.Updated > first.Updated);
        Assert.NotEqual(first.Revision, edited.Revision);
        var empty = new RouteSet([], [], []);
        var cleared = await ProfileRoutes.PublishAsync(versions, "one", empty, true, ct).ConfigureAwait(false);
        var removed = await ProfileRoutes.PublishAsync(versions, "one", null, true, ct).ConfigureAwait(false);
        Assert.Equal("ready", cleared.State);
        Assert.Equal("removed", removed.State);
        Assert.NotEqual(cleared.Revision, removed.Revision);
        Assert.True(removed.Updated > cleared.Updated);
        var second = await ProfileRoutes.PublishAsync(versions, "two", inputs, true, ct).ConfigureAwait(false);
        Assert.Equal(other, second);
    }
}

public partial class ServiceTests
{
    [Fact]
    public async Task ProfileRoutesRequireOptInAndDoNotRepeatThePayload()
    {
        using var bench = new Bench();
        var ct = TestContext.Current.CancellationToken;
        var draft = ConfigDefaults.Fresh("awg1");
        var added = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        var endpoint = added.Record!;
        var profile = ClientDefaults.Fresh(endpoint.Id, "first");
        var client = await bench.Clients.AddAsync(profile, ct).ConfigureAwait(false);
        var member = client.Record!;
        var resolver = new DnsState();
        var feature = new ProfileRoutesOffer(bench.Scopes, resolver);
        var tickets = new SpeedTickets(bench.Clock);
        var desk = Desk(bench, tickets, webSocket: feature);
        var point = Point(endpoint);
        var old = await RequestAsync(null).ConfigureAwait(false);
        Assert.False(old.TryGetProperty(ProfileRoutes.Feature, out _));
        var full = await RequestAsync("v1").ConfigureAwait(false);
        var block = full.GetProperty(ProfileRoutes.Feature);
        var addresses = block.GetProperty("addresses").GetArrayLength();
        Assert.True(addresses > 0);
        var hash = block.GetProperty("revision").GetString();
        var conditional = await RequestAsync(hash).ConfigureAwait(false);
        var stamp = conditional.GetProperty(ProfileRoutes.Feature);
        Assert.False(stamp.TryGetProperty("addresses", out _));
        var updated = stamp.GetProperty("updated").GetDateTimeOffset();
        var initial = block.GetProperty("updated").GetDateTimeOffset();
        Assert.Equal(initial, updated);

        async Task<JsonElement> RequestAsync(string? revision)
        {
            var token = Token(member.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = ServiceDesk.HelloPath;
            context.Request.Host = new HostString("vpn.example", point.Port);
            if (revision is not null)
            {
                context.Request.Headers[ProfileRoutes.Header] = revision;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(token, Web);
            using var input = new MemoryStream(bytes);
            using var output = new MemoryStream();
            context.Request.Body = input;
            context.Response.Body = output;
            await desk.AnswerAsync(context, point).ConfigureAwait(false);
            Assert.Equal(200, context.Response.StatusCode);
            var reply = (context.Response.StatusCode, output.ToArray());
            return Offered(member, endpoint, token, reply);
        }
    }
}
