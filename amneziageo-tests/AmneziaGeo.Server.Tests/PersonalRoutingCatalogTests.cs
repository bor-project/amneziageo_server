using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Routing.Template;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030
public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalHelloComparesTheAuthorizedDeviceIndexAndDetectsPresetOnlyChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var preset = await AddCatalogPresetAsync(bench, "Office", ct).ConfigureAwait(false);
        await AssignCatalogAsync(bench, ct, preset.Id).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var first = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var second = await PreparedReaderAsync(bench, owner, "laptop", ct).ConfigureAwait(false);
        var initial = await first.IndexAsync(ct, true).ConfigureAwait(false);
        await second.IndexAsync(ct, true).ConfigureAwait(false);
        var version = initial.Tag.Trim('"');
        var subscription = initial.Manifest.Subscription;
        var probe = new HelloSubscriptionProbe(HelloSubscriptionProbe.Personal, version, subscription);
        var state = bench.Services.GetRequiredService<SubscriptionState>();
        using var scope = bench.Scopes.CreateScope();
        var hello = new HelloSubscriptions(state, PanelDefaults.Settings, scope.ServiceProvider);
        var awg = Assert.Single(initial.Manifest.Items, item => item.Protocol == "awg");
        var xray = Assert.Single(initial.Manifest.Items, item => item.Protocol == "xray");
        var awgTarget = await TargetAsync(awg.Id).ConfigureAwait(false);
        var xrayTarget = await TargetAsync(xray.Id).ConfigureAwait(false);

        var current = await AskAsync(first, awgTarget, probe).ConfigureAwait(false);
        Assert.Equal("current", current.State);
        Assert.Equal(version, current.Revision);
        Assert.Contains(FeatureNames.Presets, current.Managed);
        Assert.Contains(ProfileRoutes.Feature, current.Managed);
        var same = await AskAsync(first, xrayTarget, probe).ConfigureAwait(false);
        Assert.Equal("current", same.State);
        Assert.Equal(current.Revision, same.Revision);
        Assert.Null(same.Url);
        var other = await AskAsync(second, awgTarget, probe).ConfigureAwait(false);
        Assert.Equal("check", other.State);
        Assert.Null(other.Revision);
        Assert.Empty(other.Managed);

        var edit = preset with { ReadOnly = true };
        var saved = await bench.Presets.ChangeAsync(preset.Id, edit, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var changed = await AskAsync(first, awgTarget, probe).ConfigureAwait(false);
        Assert.Equal("changed", changed.State);
        Assert.NotEqual(version, changed.Revision);
        var next = await first.IndexAsync(ct).ConfigureAwait(false);
        var nextTag = $"\"{changed.Revision}\"";
        Assert.Equal(next.Tag, nextTag);
        var kept = Assert.Single(next.Manifest.Items, item => item.Id == awg.Id);
        Assert.Equal(awg.Revision, kept.Revision);

        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, initial.Manifest.Device, false, ct).ConfigureAwait(false);
        var revoked = await AskAsync(first, xrayTarget, probe).ConfigureAwait(false);
        Assert.Equal("check", revoked.State);
        Assert.Null(revoked.Revision);

        async Task<PersonalHelloTarget> TargetAsync(Guid id)
        {
            var profile = await bench.Db.PersonalProfiles.FindAsync([id], ct).ConfigureAwait(false);
            Assert.NotNull(profile);
            Assert.NotNull(profile.BindingId);
            return new PersonalHelloTarget(profile.Protocol, profile.InterfaceId, profile.BindingId);
        }

        async Task<HelloSubscriptionVersion> AskAsync(
            Reader reader,
            PersonalHelloTarget target,
            HelloSubscriptionProbe request)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("sub.example.test");
            reader.Authorize(context.Request);
            var answer = await hello.PersonalAsync(context, request, target, ct).ConfigureAwait(false);
            return Assert.IsType<HelloSubscriptionVersion>(answer);
        }
    }

    [Fact]
    public async Task RoutingCatalogIsSharedByReadyProfilesAndBoundToTheDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        var preset = await AddCatalogPresetAsync(bench, "Office", ct).ConfigureAwait(false);
        await AssignCatalogAsync(bench, ct, preset.Id).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var first = await LegacyReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var second = await LegacyReaderAsync(bench, owner, "laptop", ct).ConfigureAwait(false);
        var pending = await first.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal("pending", pending.Manifest.State);
        Assert.Null(pending.Manifest.RoutingCatalog);
        var neighbor = await second.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, pending.Manifest.Device, true, ct).ConfigureAwait(false);
        await manager.SetDeviceAsync(owner.Id, neighbor.Manifest.Device, true, ct).ConfigureAwait(false);
        var snapshot = await first.IndexAsync(ct).ConfigureAwait(false);
        var other = await second.IndexAsync(ct).ConfigureAwait(false);
        var revision = ReadyCatalogRevision(snapshot);
        var awg = Assert.Single(snapshot.Manifest.Items, item => item.Protocol == "awg");
        var xray = Assert.Single(snapshot.Manifest.Items, item => item.Protocol == "xray");
        var address = CatalogPath(awg, revision);
        var alternate = CatalogPath(xray, revision);
        var file = await first.SendAsync(ct, address).ConfigureAwait(false);
        Assert.Equal(200, file.Status);
        var bytes = Encoding.UTF8.GetBytes(file.Body);
        var digest = SHA256.HashData(bytes);
        var hash = Convert.ToHexStringLower(digest);
        Assert.Equal(hash, revision);
        var tag = $"\"{revision}\"";
        Assert.Equal(tag, file.Tag);
        var head = await first.SendAsync(ct, alternate, method: "HEAD").ConfigureAwait(false);
        Assert.Equal(200, head.Status);
        Assert.Equal(tag, head.Tag);
        Assert.Empty(head.Body);
        var same = await first.SendAsync(ct, alternate).ConfigureAwait(false);
        Assert.Equal(200, same.Status);
        Assert.Equal(file.Body, same.Body);
        var cached = await first.SendAsync(ct, alternate, tag: tag).ConfigureAwait(false);
        Assert.Equal(304, cached.Status);
        Assert.Empty(cached.Body);
        var current = $"/{awg.Id:D}/{awg.Generation}/";
        var replaced = $"/{awg.Id:D}/{awg.Generation + 1}/";
        var stalePath = address.Replace(current, replaced, StringComparison.Ordinal);
        var stale = await first.SendAsync(ct, stalePath, tag: tag).ConfigureAwait(false);
        Assert.Equal(412, stale.Status);
        Assert.Empty(stale.Body);
        var denied = await second.SendAsync(ct, address).ConfigureAwait(false);
        Assert.Equal(404, denied.Status);
        Assert.Empty(denied.Body);

        await manager.SetDeviceAsync(owner.Id, snapshot.Manifest.Device, false, ct).ConfigureAwait(false);
        var withdrawn = await first.SendAsync(ct, alternate, tag: tag).ConfigureAwait(false);
        Assert.Equal(404, withdrawn.Status);
        Assert.Empty(withdrawn.Body);
        var surviving = ReadyCatalogRevision(other);
        var allowed = CatalogPath(other.Manifest.Items[0], surviving);
        var available = await second.SendAsync(ct, allowed).ConfigureAwait(false);
        Assert.Equal(200, available.Status);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PresetFlagsReviseTheCatalogWithoutReplacingProfiles(bool readOnly, bool isDefault)
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var preset = await AddCatalogPresetAsync(bench, "Office", ct).ConfigureAwait(false);
        await AssignCatalogAsync(bench, ct, preset.Id).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var initial = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var revision = ReadyCatalogRevision(initial);
        var path = CatalogPath(initial.Manifest.Items[0], revision);
        var original = await reader.SendAsync(ct, path).ConfigureAwait(false);
        Assert.Equal(200, original.Status);
        var ack = await reader.ConfirmAsync(initial, ct).ConfigureAwait(false);
        Assert.Equal(204, ack.Status);
        var same = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(initial.Tag, same.Tag);
        Assert.Equal(initial.Manifest.Version, same.Manifest.Version);
        var unchanged = await reader.SendAsync(ct, tag: initial.Tag).ConfigureAwait(false);
        Assert.Equal(304, unchanged.Status);

        var edit = preset with { ReadOnly = readOnly, IsDefault = isDefault };
        var saved = await bench.Presets.ChangeAsync(preset.Id, edit, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        Assert.Equal(preset.UpdatedUtc, saved.Record!.UpdatedUtc);
        var stale = await reader.SendAsync(ct, path, tag: original.Tag).ConfigureAwait(false);
        Assert.Equal(412, stale.Status);
        Assert.Empty(stale.Body);
        var outdated = await reader.ConfirmAsync(initial, ct).ConfigureAwait(false);
        Assert.Equal(412, outdated.Status);
        var current = await reader.IndexAsync(ct).ConfigureAwait(false);
        var next = ReadyCatalogRevision(current);
        Assert.NotEqual(revision, next);
        Assert.NotEqual(initial.Tag, current.Tag);
        Assert.True(current.Manifest.Version > initial.Manifest.Version);
        Assert.Equal(2, current.Manifest.Items.Count);
        foreach (var item in current.Manifest.Items)
        {
            var old = Assert.Single(initial.Manifest.Items, prior => prior.Id == item.Id);
            Assert.Equal(old.Generation, item.Generation);
            Assert.Equal(old.Revision, item.Revision);
            Assert.Equal(old.Url, item.Url);
        }

        var catalog = await ReadCatalogAsync(reader, current, ct).ConfigureAwait(false);
        var list = Assert.Single(catalog.Presets.Lists);
        Assert.Equal(preset.Uid, list.Id);
        Assert.Equal(readOnly, list.ReadOnly);
        Assert.Equal(isDefault, list.Default);
        var applied = await reader.ConfirmAsync(current, ct).ConfigureAwait(false);
        Assert.Equal(204, applied.Status);
    }

    [Fact]
    public async Task RoutingCatalogTracksAssignmentOrderSourceChangesAndExplicitRemoval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var alpha = await AddCatalogPresetAsync(bench, "Alpha", ct).ConfigureAwait(false);
        var zulu = await AddCatalogPresetAsync(bench, "Zulu", ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var empty = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Null(empty.Manifest.RoutingCatalog);
        var payload = JsonSerializer.SerializeToElement(empty.Manifest, FederationProtocol.Json);
        var advertised = payload.TryGetProperty("routingCatalog", out _);
        Assert.False(advertised);
        await AssignCatalogAsync(bench, ct, zulu.Id, alpha.Id).ConfigureAwait(false);
        var assigned = await reader.IndexAsync(ct).ConfigureAwait(false);
        var initial = ReadyCatalogRevision(assigned);
        var catalog = await ReadCatalogAsync(reader, assigned, ct).ConfigureAwait(false);
        Assert.True(catalog.Presets.Only);
        Assert.Collection(catalog.Presets.Lists,
            item => Assert.Equal(zulu.Uid, item.Id),
            item => Assert.Equal(alpha.Uid, item.Id));
        Assert.Contains("proxy|geosite:youtube", catalog.Presets.Lists[0].Rules);
        var sources = await bench.Geo.ListAsync(ct).ConfigureAwait(false);
        var source = sources.First(item => item.IsEnabled);
        Assert.Equal(source.Url, catalog.Sources.Items[0].Url);

        await AssignCatalogAsync(bench, ct, alpha.Id, zulu.Id).ConfigureAwait(false);
        var reordered = await reader.IndexAsync(ct).ConfigureAwait(false);
        var ordered = ReadyCatalogRevision(reordered);
        Assert.NotEqual(initial, ordered);
        var updated = await ReadCatalogAsync(reader, reordered, ct).ConfigureAwait(false);
        Assert.Equal(alpha.Uid, updated.Presets.Lists[0].Id);
        var moved = source with { Url = "https://geo.example.test/replacement.dat" };
        var saved = await bench.Geo.ChangeAsync(source.Id, moved, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var changed = await reader.IndexAsync(ct).ConfigureAwait(false);
        var revision = ReadyCatalogRevision(changed);
        Assert.NotEqual(ordered, revision);
        Assert.True(changed.Manifest.Version > reordered.Manifest.Version);
        var refreshed = await ReadCatalogAsync(reader, changed, ct).ConfigureAwait(false);
        Assert.Equal(moved.Url, refreshed.Sources.Items[0].Url);

        await AssignCatalogAsync(bench, ct).ConfigureAwait(false);
        var removed = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.NotNull(removed.Manifest.RoutingCatalog);
        Assert.Equal("removed", removed.Manifest.RoutingCatalog.State);
        Assert.True(removed.Manifest.Version > changed.Manifest.Version);
        var stalePath = CatalogPath(changed.Manifest.Items[0], revision);
        var stale = await reader.SendAsync(ct, stalePath).ConfigureAwait(false);
        Assert.Equal(412, stale.Status);
        Assert.Empty(stale.Body);
        var again = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(removed.Tag, again.Tag);
        await AssignCatalogAsync(bench, ct, alpha.Id, zulu.Id).ConfigureAwait(false);
        var restored = await reader.IndexAsync(ct).ConfigureAwait(false);
        var reissued = ReadyCatalogRevision(restored);
        Assert.Equal(revision, reissued);
        Assert.True(restored.Manifest.Version > removed.Manifest.Version);
    }

    [Fact]
    public async Task RoutingCatalogPreservesRulesAndIgnoresUnassignedPresets()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var preset = await AddCatalogPresetAsync(bench, "First", ct).ConfigureAwait(false);
        await AssignCatalogAsync(bench, ct, preset.Id).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var initial = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var prior = ReadyCatalogRevision(initial);
        await AddCatalogPresetAsync(bench, "Other", ct).ConfigureAwait(false);
        var same = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(initial.Tag, same.Tag);
        var draft = preset with
        {
            Name = "Updated",
            Direct = ["192.0.2.0/24"],
            Block = ["block.example.test"],
            Full = true,
            AllUdp = true,
        };
        var saved = await bench.Presets.ChangeAsync(preset.Id, draft, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var changed = await reader.IndexAsync(ct).ConfigureAwait(false);
        var next = ReadyCatalogRevision(changed);
        Assert.NotEqual(prior, next);
        var catalog = await ReadCatalogAsync(reader, changed, ct).ConfigureAwait(false);
        var list = Assert.Single(catalog.Presets.Lists);
        Assert.Equal("Updated", list.Name);
        Assert.True(list.AllUdp);
        Assert.True(list.Full);
        Assert.Contains("proxy|geosite:youtube", list.Rules);
        Assert.Contains("direct|cidr:192.0.2.0/24", list.Rules);
        Assert.Contains("block|domain:block.example.test", list.Rules);
    }

    private static async Task<RoutingPreset> AddCatalogPresetAsync(
        Bench bench,
        string name,
        CancellationToken ct)
    {
        var draft = new RoutingPreset { Name = name, Proxy = ["geosite:youtube"] };
        var added = await bench.Presets.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        Assert.NotNull(added.Record);
        return added.Record;
    }

    private static async Task AssignCatalogAsync(
        Bench bench,
        CancellationToken ct,
        params long[] presets)
    {
        var template = new ClientTemplate
        {
            Name = TemplateDefaults.Name,
            AllowedIps = ["192.0.2.0/24"],
            Presets = presets,
            PresetsOnly = presets.Length > 0
        };
        var saved = await bench.Templates.ChangeDefaultAsync(template, null, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
    }

    private static string ReadyCatalogRevision(IndexResponse index)
    {
        var catalog = index.Manifest.RoutingCatalog;
        Assert.NotNull(catalog);
        Assert.Equal("ready", catalog.State);
        Assert.NotNull(catalog.Revision);
        return catalog.Revision;
    }

    private static string CatalogPath(PersonalItem item, string revision)
    {
        Assert.Equal("ready", item.State);
        Assert.NotNull(item.Url);
        var previous = $"{item.Revision}?format=mixed";
        var next = $"{revision}/catalog?format=mixed";
        return item.Url.Replace(previous, next, StringComparison.Ordinal);
    }

    private static async Task<(PresetsFeature Presets, SourcesFeature Sources)> ReadCatalogAsync(
        Reader reader,
        IndexResponse index,
        CancellationToken ct)
    {
        var revision = ReadyCatalogRevision(index);
        var path = CatalogPath(index.Manifest.Items[0], revision);
        var file = await reader.SendAsync(ct, path).ConfigureAwait(false);
        Assert.Equal(200, file.Status);
        using var json = JsonDocument.Parse(file.Body);
        var lists = json.RootElement.GetProperty("presets");
        var items = json.RootElement.GetProperty("sources");
        var presets = lists.Deserialize<PresetsFeature>(FederationProtocol.Json);
        var sources = items.Deserialize<SourcesFeature>(FederationProtocol.Json);
        Assert.NotNull(presets);
        Assert.NotNull(sources);
        return (presets, sources);
    }
}
#pragma warning restore xUnit1030
