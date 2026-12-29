using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    private const string SettingsPath = PanelPath + "/profile-settings/";

    [Fact]
    public async Task ProfileSettingsRequirePermissionAndKeepIndependentRevisionsDuringAdoption()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposable = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ManageClients, Scopes.ReadState);
        using var viewer = PanelClient(bench, app, Scopes.ReadState);
        var awg = $"{SettingsPath}awg/{pair.Peer.Id}";
        var xray = $"{SettingsPath}xray/{pair.Configuration:D}";
        var mtu = new SettingValue("mtu", false, "1350");
        var hold = new SettingValue("hold", true, "1");
        var inbound = new SettingValue("inbound", true, "0");
        var initial = new ProfileSettings(0, [mtu, hold, inbound]);
        using var denied = await viewer.GetAsync(awg, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var refused = await viewer.PutAsJsonAsync(awg, initial, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var before = await api.GetFromJsonAsync<ProfileSettings>(awg, ct).ConfigureAwait(false);
        Assert.Equal(0, before!.Revision);
        Assert.Empty(before.Sections);

        var incomplete = new { revision = 0, sections = new[] { new { id = "hold", value = "1" } } };
        using var malformed = await api.PutAsJsonAsync(awg, incomplete, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        var duplicate = new ProfileSettings(0, [mtu, mtu]);
        using var rejected = await api.PutAsJsonAsync(awg, duplicate, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var changes = await WriteSettingsAsync(api, awg, initial, ct).ConfigureAwait(false);
        Assert.Equal(1, changes.Revision);
        var sorted = new[] { hold, inbound, mtu };
        Assert.Equal(sorted, changes.Sections);
        var repeated = initial with { Revision = 1 };
        var repeatedResult = await WriteSettingsAsync(api, awg, repeated, ct).ConfigureAwait(false);
        Assert.Equal(1, repeatedResult.Revision);
        using var incompatible = await api.PutAsJsonAsync(xray, initial, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, incompatible.StatusCode);
        var routing = new SettingValue("routing", false, "1");
        var alternative = new ProfileSettings(0, [routing]);
        var other = await WriteSettingsAsync(api, xray, alternative, ct).ConfigureAwait(false);
        Assert.Equal(1, other.Revision);
        var firstReview = await AdoptionPreviewAsync(api, pair.Draft, ct).ConfigureAwait(false);
        var old = pair.Draft with { Confirmation = firstReview.Confirmation };
        var forced = mtu with { Required = true };
        var update = new ProfileSettings(changes.Revision, [forced]);
        var attempt1 = api.PutAsJsonAsync(awg, update, ct);
        var attempt2 = api.PutAsJsonAsync(awg, update, ct);
        var results = await Task.WhenAll(attempt1, attempt2).ConfigureAwait(false);
        using var success = Assert.Single(results, item => item.StatusCode == HttpStatusCode.OK);
        using var conflict = Assert.Single(results, item => item.StatusCode == HttpStatusCode.Conflict);
        var current = await api.GetFromJsonAsync<ProfileSettings>(awg, ct).ConfigureAwait(false);
        Assert.Equal(2, current!.Revision);
        var currentMtu = Assert.Single(current.Sections);
        Assert.Equal(forced, currentMtu);
        var apply = AdoptionPath + "/apply";
        using var stale = await api.PostAsJsonAsync(apply, old, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var review = await AdoptionPreviewAsync(api, pair.Draft, ct).ConfigureAwait(false);
        var approved = pair.Draft with { Confirmation = review.Confirmation };
        var assigned = await ApplyAdoptionAsync(api, approved, ct).ConfigureAwait(false);
        using var previous = await api.GetAsync(awg, ct).ConfigureAwait(false);
        using var retired = await api.GetAsync(xray, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NotFound, previous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
        var adopted = await bench.Db.PersonalProfiles.AsNoTracking().Where(p => p.DeviceId == assigned.DeviceId)
            .ToArrayAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, adopted.Length);
        foreach (var profile in adopted)
        {
            var path = $"{SettingsPath}personal/{profile.Id:D}";
            var migrated = await api.GetFromJsonAsync<ProfileSettings>(path, ct).ConfigureAwait(false);
            var expected = profile.LegacyMember!.StartsWith("xray-", StringComparison.Ordinal) ? routing : forced;
            var section = Assert.Single(migrated!.Sections);
            Assert.Equal(expected, section);
        }
    }

    [Fact]
    public async Task ProfileSettingsPublishOnlyTheAuthorizedProjectionAndWithdrawItByRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var first = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.All(first.Manifest.Items, item => Assert.Null(item.ClientSettings));
        var app = PanelApplication(publisher);
        await using var disposable = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(publisher, app, Scopes.ManageClients, Scopes.ReadState);
        var remote = Assert.Single(first.Manifest.Items, item => item.Server == link.ProviderId && item.Protocol == "xray");
        var local = Assert.Single(first.Manifest.Items, item => item.Server == link.PublisherId && item.Protocol == "awg");
        var one = $"{SettingsPath}personal/{remote.Id:D}";
        var two = $"{SettingsPath}personal/{local.Id:D}";
        var shared = new SettingValue("mtu", false, "1350");
        var recommended = new ProfileSettings(0, [shared]);
        var required = new ProfileSettings(0, [shared with { Required = true }]);
        await WriteSettingsAsync(api, one, recommended, ct).ConfigureAwait(false);
        await WriteSettingsAsync(api, two, required, ct).ConfigureAwait(false);
        var published = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.True(published.Manifest.Version > first.Manifest.Version);
        foreach (var item in published.Manifest.Items)
        {
            var matching = Assert.Single(first.Manifest.Items, original => original.Id == item.Id);
            Assert.Equal(matching.Revision, item.Revision);
            Assert.Equal(matching.Url, item.Url);
            if (item.Id != remote.Id && item.Id != local.Id)
            {
                Assert.Null(item.ClientSettings);
                continue;
            }

            var settings = item.ClientSettings;
            Assert.NotNull(settings);
            Assert.Equal(link.PublisherId, settings.Issuer);
            Assert.Equal(item.Protocol, settings.Protocol);
            var id = item.Id.ToString("D");
            Assert.Equal(id, settings.Profile);
            Assert.Equal(1, settings.Revision);
            var value = Assert.Single(settings.Sections);
            Assert.Equal(item.Id == local.Id, value.Required);
            Assert.Equal("1350", value.Value);
        }

        var unchanged = await setup.Reader.SendAsync(ct, tag: published.Tag).ConfigureAwait(false);
        Assert.Equal(304, unchanged.Status);
        var pinned = required with { Revision = 1 };
        await WriteSettingsAsync(api, one, pinned, ct).ConfigureAwait(false);
        var revision = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var changed = Assert.Single(revision.Manifest.Items, row => row.Id == remote.Id);
        var locked = Assert.Single(changed.ClientSettings!.Sections);
        var earlier = Assert.Single(published.Manifest.Items, row => row.Id == remote.Id);
        var original = Assert.Single(earlier.ClientSettings!.Sections);
        Assert.NotEqual(original.Hash, locked.Hash);
        Assert.True(locked.Required);
        Assert.Equal(2, changed.ClientSettings.Revision);

        var released = recommended with { Revision = 2 };
        await WriteSettingsAsync(api, one, released, ct).ConfigureAwait(false);
        var relaxed = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var unlocked = Assert.Single(relaxed.Manifest.Items, row => row.Id == remote.Id);
        var after = Assert.Single(unlocked.ClientSettings!.Sections);
        Assert.False(after.Required);
        Assert.Equal(original.Hash, after.Hash);
        Assert.Equal(3, unlocked.ClientSettings.Revision);
        Assert.True(relaxed.Manifest.Version > revision.Manifest.Version);

        link.Disconnected = true;
        var waiting = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var pending = Assert.Single(waiting.Manifest.Items, row => row.Id == remote.Id);
        Assert.Null(pending.ClientSettings);
        Assert.Equal("pending", pending.State);
        link.Disconnected = false;
        var reset = new ProfileSettings(3, []);
        await WriteSettingsAsync(api, one, reset, ct).ConfigureAwait(false);
        var withdrawn = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var cleared = Assert.Single(withdrawn.Manifest.Items, row => row.Id == remote.Id);
        Assert.Equal(4, cleared.ClientSettings!.Revision);
        Assert.Empty(cleared.ClientSettings.Sections);
        var retained = Assert.Single(withdrawn.Manifest.Items, row => row.Id == local.Id);
        Assert.Equal(1, retained.ClientSettings!.Revision);
        var providerConfigs = await provider.Db.XrayConfigurations.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        Assert.All(providerConfigs, row => Assert.Null(row.ClientSettingsJson));
    }

    [Theory]
    [InlineData("mtu", false, "1279")]
    [InlineData("mtu", true, "1501")]
    [InlineData("mtu", false, "+1400")]
    [InlineData("mtu", false, "1300\n")]
    [InlineData("hold", true, "0")]
    [InlineData("inbound", false, "1")]
    [InlineData("routing", true, "false")]
    [InlineData("ipv6", false, "1")]
    [InlineData("localProxy", true, "1")]
    public void ProfileSettingsRejectInvalidSections(string id, bool required, string value)
    {
        var entry = new SettingValue(id, required, value);
        var policy = new ProfileSettings(0, [entry]);
        var valid = policy.ValidFor("awg");
        Assert.False(valid);
    }

    [Fact]
    public void ProfileSettingsMatchThePublishedClientExample()
    {
        var input = new SettingValue[]
        {
            new("hold", true, "1"),
            new("inbound", true, "0"),
            new("ipv6", false, "auto"),
            new("mtu", false, "1350"),
            new("routing", true, "0")
        };
        var settings = new ProfileSettings(7, input);
        var issuer = Guid.Parse("7bd36178-61c7-4a69-8c81-015cededa354");
        var json = settings.Encode();
        var published = PublishedSettings.For(issuer, "awg/3/45", "awg", json);
        var assembly = typeof(PersonalAccessTests).Assembly;
        using var example = assembly.GetManifestResourceStream("client-settings-v1.json");
        Assert.NotNull(example);
        using var document = JsonDocument.Parse(example);
        foreach (var options in new[] { JsonSerializerOptions.Web, FederationProtocol.Json })
        {
            var actual = JsonSerializer.SerializeToElement(published, options);
            var expected = document.RootElement;
            var equal = JsonElement.DeepEquals(expected, actual);
            Assert.True(equal);
        }
    }

    [Fact]
    public void ProfileSettingsHashDoesNotIncludeThePublisherOrRevision()
    {
        var mtu = new SettingValue("mtu", false, "1350");
        var hold = new SettingValue("hold", true, "1");
        var duplicate = new ProfileSettings(1, [mtu, mtu]);
        var valid = duplicate.ValidFor("awg");
        Assert.False(valid);
        var policy = new ProfileSettings(1, [hold, mtu]);
        var json = policy.Encode();
        var issuer = Guid.NewGuid();
        var published = PublishedSettings.For(issuer, "awg/3/45", "awg", json);
        Assert.NotNull(published);
        Assert.Equal("bb1dbd83b18f2718b16a0b4017eb0906bf4f7f51b0685cf0dd717034c70dae2d", published.Sections[0].Hash);
        Assert.Equal("077703665b2dc685e4b67e58d1b92b195b820ef10e38fc1efe5915c17defceed", published.Sections[1].Hash);
        var second = policy with { Revision = 2 };
        var encoded = second.Encode();
        var peer = Guid.NewGuid();
        var profile = Guid.NewGuid().ToString("D");
        var next = PublishedSettings.For(peer, profile, "xray", encoded);
        Assert.Equal(published.Sections, next!.Sections);
    }

    private static async Task<ProfileSettings> WriteSettingsAsync(
        HttpClient api,
        string path,
        ProfileSettings draft,
        CancellationToken ct)
    {
        using var response = await api.PutAsJsonAsync(path, draft, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await response.Content.ReadFromJsonAsync<ProfileSettings>(ct).ConfigureAwait(false);
        Assert.NotNull(saved);
        return saved;
    }
}

public partial class ServiceTests
{
    [Fact]
    public async Task ProfileSettingsRequireAnAwgProofAndSupportedVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var draft = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.test" };
        var config = await bench.Configs.AddAsync(draft, ct).ConfigureAwait(false);
        var endpoint = config.Record!;
        var initial = ClientDefaults.Fresh(endpoint.Id, "first");
        var added = await bench.Clients.AddAsync(initial, ct).ConfigureAwait(false);
        var member = added.Record!;
        var mtu = new SettingValue("mtu", false, "1350");
        var settings = new ProfileSettings(1, [mtu]);
        var row = await bench.Db.Clients.SingleAsync(ct).ConfigureAwait(false);
        row.ClientSettingsJson = settings.Encode();
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);
        var point = Point(endpoint);
        var tickets = new SpeedTickets(bench.Clock);
        var feature = new ProfileSettingsOffer(bench.Scopes);
        var desk = Desk(bench, tickets, webSocket: feature);
        var token = Token(member.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
        var unsupported = await AskAsync(desk, point, token).ConfigureAwait(false);
        var legacy = Offered(member, endpoint, token, unsupported);
        var exposed = legacy.TryGetProperty(ClientSettingsSnapshot.Feature, out _);
        Assert.False(exposed);
        var current = Token(member.PrivateKey, endpoint.PublicKey, bench.Clock.Now);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(current, Web);
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = ServiceDesk.HelloPath;
        context.Request.Headers[ClientSettingsSnapshot.Header] = "v1";
        context.Request.Host = new HostString("vpn.example.test", point.Port);
        using var request = new MemoryStream(bytes);
        using var body = new MemoryStream();
        context.Request.Body = request;
        context.Response.Body = body;
        await desk.AnswerAsync(context, point).ConfigureAwait(false);
        var answer = (context.Response.StatusCode, body.ToArray());
        var features = Offered(member, endpoint, current, answer);
        var document = features.GetProperty(ClientSettingsSnapshot.Feature);
        var offer = document.Deserialize<ClientSettingsSnapshot>(Web);
        var expected = $"awg/{endpoint.Id}/{member.Id}";
        var identity = bench.Services.GetRequiredService<FederationStore>();
        var issuer = await identity.GetIdentityAsync(ct).ConfigureAwait(false);
        Assert.Equal(issuer, offer!.Issuer);
        Assert.Equal(expected, offer.Profile);
        Assert.Equal("awg", offer.Protocol);
        var section = Assert.Single(offer.Sections);
        Assert.Equal("1350", section.Value);
        Assert.False(section.Required);
    }
}
#pragma warning restore xUnit1030
