using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalFeedRetriesAnUnavailableProfileWithoutWithdrawingItsNeighbors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Register);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        var pending = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, pending.Manifest.Device, true, ct).ConfigureAwait(false);
        var ready = await reader.IndexAsync(ct).ConfigureAwait(false);
        var awg = ready.Manifest.Items[0];
        var xray = ready.Manifest.Items[1];
        var host = bench.Services.GetRequiredService<FileAvailability>();
        host.Offline = true;
        var missed = await reader.SendAsync(ct, awg.Url).ConfigureAwait(false);
        Assert.Equal(503, missed.Status);
        Assert.Empty(missed.Body);
        var interrupted = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Empty(interrupted.Manifest.Revoked);
        Assert.Equal("pending", interrupted.Manifest.Items[0].State);
        Assert.Equal(xray, interrupted.Manifest.Items[1]);
        var cached = await reader.SendAsync(ct, tag: interrupted.Tag).ConfigureAwait(false);
        Assert.Equal(304, cached.Status);
        host.Offline = false;
        var recovered = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(awg, recovered.Manifest.Items[0]);
        Assert.True(recovered.Manifest.Version > interrupted.Manifest.Version);
        var restored = await reader.SendAsync(ct, awg.Url).ConfigureAwait(false);
        Assert.Equal(200, restored.Status);

        static void Register(IServiceCollection services)
        {
            FeedServices(services);
            services.AddSingleton<FileAvailability>();
            services.AddScoped<PersonalAwgFileSource>();
            services.AddKeyedScoped<IPersonalFileSource, IntermittentFile>(AccessProtocol.Awg);
        }
    }

    private sealed class FileAvailability
    {
        internal bool Offline { get; set; }
    }

    private sealed class IntermittentFile : IPersonalFileSource
    {
        private readonly FileAvailability _availability;
        private readonly PersonalAwgFileSource _source;

        /// <summary>
        /// ctor
        /// </summary>
        public IntermittentFile(
            FileAvailability availability,
            PersonalAwgFileSource source)
        {
            _availability = availability;
            _source = source;
        }

        public Task<PersonalFile?> ReadAsync(
            PersonalProfileEntity profile,
            string host,
            CancellationToken ct)
        {
            if (_availability.Offline)
            {
                throw new IOException("Test profile unavailable.");
            }

            return _source.ReadAsync(profile, host, ct);
        }

        public Task<PersonalFile?> ReadDelegatedAsync(
            DelegatedProfileEntity profile,
            string host,
            CancellationToken ct) => _source.ReadDelegatedAsync(profile, host, ct);
    }

    [Fact]
    public async Task FailedPersonalPublicationRollsBackEnrollmentAndRetriesWithOneVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var phone = await PreparedReaderAsync(bench, owner, "tablet", ct).ConfigureAwait(false);
        const string fail = """
            CREATE TRIGGER FailPersonalPublication
            BEFORE UPDATE OF PublishedRevision ON PersonalDevices
            BEGIN SELECT RAISE(ABORT, 'publication interrupted'); END;
            """;
        const string resume = "DROP TRIGGER FailPersonalPublication;";
        await bench.Db.Database.ExecuteSqlRawAsync(fail, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<DbUpdateException>(() => phone.SendAsync(ct, enroll: true)).ConfigureAwait(false);
        var count = await bench.Db.PersonalDevices.CountAsync(d => d.InstallationHash != null, ct).ConfigureAwait(false);
        Assert.Equal(0, count);
        await bench.Db.Database.ExecuteSqlRawAsync(resume, ct).ConfigureAwait(false);
        var first = await phone.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal(1, first.Manifest.Version);
        var retry = await phone.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal(first.Tag, retry.Tag);
        var current = await bench.Db.PersonalDevices.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(first.Manifest.Device, current.Id);
        Assert.Equal(1, current.PublishedRevision);
        Assert.Equal(0, current.AppliedRevision);
    }

    [Fact]
    public async Task SignedMixedIndexKeepsIsolatedFilesAndConfirmsOnlyTheCurrentSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var phone = await LegacyReaderAsync(bench, owner, "phone", ct).ConfigureAwait(false);
        var other = await LegacyReaderAsync(bench, owner, "laptop", ct).ConfigureAwait(false);
        var pending = await phone.IndexAsync(ct, true).ConfigureAwait(false);
        Assert.Equal("pending", pending.Manifest.State);
        Assert.Empty(pending.Manifest.Items);
        Assert.Empty(pending.Manifest.Title);
        var neighbor = await other.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var id = pending.Manifest.Device;
        await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        await manager.SetDeviceAsync(owner.Id, neighbor.Manifest.Device, true, ct).ConfigureAwait(false);

        var snapshot = await phone.IndexAsync(ct).ConfigureAwait(false);
        var index = snapshot.Manifest;
        Assert.Equal("allowed", index.State);
        Assert.Equal(id, index.Device);
        Assert.True(index.Version > pending.Manifest.Version);
        Assert.Equal(2, index.Items.Count);
        Assert.Empty(index.Revoked);
        Assert.NotEmpty(index.Title);
        Assert.Equal("awg", index.Items[0].Protocol);
        Assert.Equal("xray", index.Items[1].Protocol);
        var same = await phone.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal(snapshot.Tag, same.Tag);
        Assert.Equal(index.Version, same.Manifest.Version);
        var cached = await phone.SendAsync(ct, tag: snapshot.Tag).ConfigureAwait(false);
        Assert.Equal(304, cached.Status);
        Assert.Empty(cached.Body);
        foreach (var item in index.Items)
        {
            Assert.Equal("ready", item.State);
            Assert.Equal(item.Order, item.Priority);
            Assert.NotNull(item.Url);
            var file = await phone.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(200, file.Status);
            var digest = SubscriptionAnswer.ConfigRevision(file.Body);
            Assert.Equal(item.Revision, digest);
            var tag = $"\"{digest}\"";
            Assert.Equal(tag, file.Tag);
            var again = await phone.SendAsync(ct, item.Url, tag: tag).ConfigureAwait(false);
            Assert.Equal(304, again.Status);
            var denied = await other.SendAsync(ct, item.Url, tag: tag).ConfigureAwait(false);
            Assert.Equal(404, denied.Status);
            Assert.Empty(denied.Body);
        }

        var stale = await phone.ConfirmAsync(pending, ct).ConfigureAwait(false);
        Assert.Equal(412, stale.Status);
        var foreign = await other.ConfirmAsync(snapshot, ct).ConfigureAwait(false);
        Assert.Equal(412, foreign.Status);
        var applied = await phone.ConfirmAsync(snapshot, ct).ConfigureAwait(false);
        Assert.Equal(204, applied.Status);
        var repeat = await phone.ConfirmAsync(snapshot, ct).ConfigureAwait(false);
        Assert.Equal(204, repeat.Status);
        var devices = await bench.Db.PersonalDevices.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var current = devices.Single(d => d.Id == id);
        Assert.Equal(index.Version, current.AppliedRevision);
        var second = devices.Single(d => d.Id != id);
        Assert.Equal(0, second.AppliedRevision);

        var configs = await bench.Configs.ListAsync(ct).ConfigureAwait(false);
        var endpoint = Assert.Single(configs);
        var moved = endpoint with { Host = "changed.example.test" };
        var update = await bench.Configs.ChangeAsync(endpoint.Id, moved, ct).ConfigureAwait(false);
        Assert.True(update.IsOk, update.Message);
        var changed = await phone.SendAsync(ct, index.Items[0].Url).ConfigureAwait(false);
        Assert.Equal(412, changed.Status);
        Assert.Empty(changed.Body);
        var outdated = await phone.ConfirmAsync(snapshot, ct).ConfigureAwait(false);
        Assert.Equal(412, outdated.Status);
        var refreshed = await phone.IndexAsync(ct).ConfigureAwait(false);
        Assert.True(refreshed.Manifest.Version > index.Version);
        Assert.Equal(index.Items[0].Id, refreshed.Manifest.Items[0].Id);
        Assert.NotEqual(index.Items[0].Revision, refreshed.Manifest.Items[0].Revision);
        Assert.Equal(index.Items[1], refreshed.Manifest.Items[1]);
    }

    [Fact]
    public async Task PersonalWatchWakesForRevocationAndOldFilesStayClosedAfterReapproval()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "phone", ct).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var first = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var id = first.Manifest.Device;
        await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        var ready = await reader.IndexAsync(ct).ConfigureAwait(false);
        await manager.SetPublishedAsync(owner.Id, false, ct).ConfigureAwait(false);
        var paused = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal("unpublished", paused.Manifest.State);
        Assert.Empty(paused.Manifest.Items);
        Assert.Empty(paused.Manifest.Revoked);
        var unavailable = await reader.SendAsync(ct, ready.Manifest.Items[0].Url).ConfigureAwait(false);
        Assert.Equal(404, unavailable.Status);
        await manager.SetPublishedAsync(owner.Id, true, ct).ConfigureAwait(false);
        var resumed = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.True(resumed.Manifest.Version > paused.Manifest.Version);
        var head = reader.SendAsync(ct, method: "HEAD", tag: resumed.Tag);
        Assert.False(head.IsCompleted);
        await manager.SetDeviceAsync(owner.Id, id, false, ct).ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(5);
        var notice = await head.WaitAsync(timeout, ct).ConfigureAwait(false);
        Assert.Equal(200, notice.Status);
        Assert.Empty(notice.Body);
        var off = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal("revoked", off.Manifest.State);
        Assert.Empty(off.Manifest.Items);
        Assert.Equal(2, off.Manifest.Revoked.Count);
        Assert.Equal(off.Tag, notice.Tag);
        foreach (var item in ready.Manifest.Items)
        {
            Assert.Contains(off.Manifest.Revoked, row => row.Id == item.Id && row.Generation > item.Generation);
            var file = await reader.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(404, file.Status);
        }

        var confirmed = await reader.ConfirmAsync(off, ct).ConfigureAwait(false);
        Assert.Equal(204, confirmed.Status);
        await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        var restored = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Empty(restored.Manifest.Revoked);
        foreach (var item in ready.Manifest.Items)
        {
            var replacement = restored.Manifest.Items.Single(row => row.Id == item.Id);
            Assert.NotEqual(item.Revision, replacement.Revision);
            var retired = await reader.SendAsync(ct, item.Url).ConfigureAwait(false);
            Assert.Equal(412, retired.Status);
        }

        await manager.SetEnabledAsync(owner.Id, false, ct).ConfigureAwait(false);
        var blocked = await reader.IndexAsync(ct).ConfigureAwait(false);
        Assert.Equal("blocked", blocked.Manifest.State);
        Assert.Equal(2, blocked.Manifest.Revoked.Count);
        Assert.Empty(blocked.Manifest.Items);
    }

    [Fact]
    public async Task PersonalFeedRejectsForeignProofBeforeRegistrationAndNeverFallsBackToLegacy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        var reader = new Reader(bench, owner.SubscriptionId, owner.Token, "phone");
        var stranger = Guid.NewGuid();
        var wrong = new Reader(bench, stranger, owner.Token, "phone");
        var foreign = await wrong.SendAsync(ct, enroll: true).ConfigureAwait(false);
        Assert.Equal(404, foreign.Status);
        var unknown = await reader.SendAsync(ct).ConfigureAwait(false);
        Assert.Equal(404, unknown.Status);
        var head = await reader.SendAsync(ct, method: "HEAD", enroll: true).ConfigureAwait(false);
        Assert.Equal(404, head.Status);
        var plain = await reader.SendAsync(ct, enroll: true, secure: false).ConfigureAwait(false);
        Assert.Equal(404, plain.Status);
        var duplicate = await reader.SendAsync(ct, enroll: true, duplicate: true).ConfigureAwait(false);
        Assert.Equal(404, duplicate.Status);
        var invalid = await reader.SendAsync(ct, enroll: true, host: "other.example.test").ConfigureAwait(false);
        Assert.Equal(404, invalid.Status);
        var legacy = reader.Root + "?format=xray";
        var fallback = await reader.SendAsync(ct, legacy, enroll: true).ConfigureAwait(false);
        Assert.Equal(404, fallback.Status);
        var old = await reader.SendAsync(ct, enroll: true).ConfigureAwait(false);
        Assert.Equal(404, old.Status);
        var registered = await bench.Db.PersonalDevices.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, registered);
        reader = await LegacyReaderAsync(bench, owner, "phone", ct).ConfigureAwait(false);
        var current = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var spoofed = new Reader(bench, owner.SubscriptionId, owner.Token, "phone");
        var forged = await spoofed.SendAsync(ct, tag: current.Tag, enroll: true).ConfigureAwait(false);
        Assert.Equal(404, forged.Status);
        Assert.Empty(forged.Tag);
        var pending = await reader.ConfirmAsync(current, ct).ConfigureAwait(false);
        Assert.Equal(409, pending.Status);
        var saved = await bench.Db.PersonalDevices.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, saved.AppliedRevision);
    }

    [Fact]
    public async Task PersonalFeedPublishesPartialResultsAndKeepsExplicitWithdrawals()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var reader = await PreparedReaderAsync(bench, owner, "phone", ct).ConfigureAwait(false);
        var first = await reader.IndexAsync(ct, true).ConfigureAwait(false);
        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        var id = first.Manifest.Device;
        await manager.SetDeviceAsync(owner.Id, id, true, ct).ConfigureAwait(false);
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() => reader.IndexAsync(ct), ct)).ToArray();
        var concurrent = await Task.WhenAll(tasks).ConfigureAwait(false);
        var tags = concurrent.Select(row => row.Tag).Distinct();
        Assert.Single(tags);

        var initial = concurrent[0].Manifest;
        var awg = initial.Items[0];
        var xray = initial.Items[1];
        var targets = await bench.Db.PersonalTemplateTargets.AsNoTracking().ToArrayAsync(ct).ConfigureAwait(false);
        var local = targets.Single(t => t.Protocol == AccessProtocol.Xray);
        var remoteId = Guid.NewGuid();
        var remote = new AccessInterface(remoteId, AccessProtocol.Xray, local.InterfaceId);
        var retained = new AccessInterface(local.ServerId, local.Protocol, local.InterfaceId);
        var selection = new InterfaceSelection[] { new(retained, 0), new(remote, 1) };
        var assignments = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var offline = new HashSet<Guid> { remoteId };
        var active = new HashSet<Guid> { awg.Id };
        var signals = new AssignmentSignals(offline, active);
        var preview = await assignments.PreviewAsync(null, selection, signals, ct).ConfigureAwait(false);
        await bench.Db.AloneAsync(() => assignments.ApplyTemplateAsync(preview, signals, ct), ct).ConfigureAwait(false);
        var held = await reader.SendAsync(ct, awg.Url).ConfigureAwait(false);
        Assert.Equal(404, held.Status);
        await manager.ReconcileAsync(owner.Id, ct).ConfigureAwait(false);
        var partial = await reader.IndexAsync(ct).ConfigureAwait(false);
        var withdrawn = Assert.Single(partial.Manifest.Revoked);
        Assert.Equal(awg.Id, withdrawn.Id);
        Assert.Equal(xray.Id, partial.Manifest.Items[0].Id);
        Assert.Equal("ready", partial.Manifest.Items[0].State);
        var pending = partial.Manifest.Items[1];
        Assert.Equal("pending", pending.State);
        Assert.Null(pending.Url);
        Assert.Null(pending.Revision);
        var file = await reader.SendAsync(ct, partial.Manifest.Items[0].Url).ConfigureAwait(false);
        Assert.Equal(200, file.Status);
        var ack = await reader.ConfirmAsync(partial, ct).ConfigureAwait(false);
        Assert.Equal(409, ack.Status);
        var refused = await reader.SendAsync(ct, awg.Url).ConfigureAwait(false);
        Assert.Equal(404, refused.Status);
    }

    private static void FeedServices(IServiceCollection services)
    {
        Services(services);
        services.AddSingleton<SubscriptionChanges>();
        var settings = SubscriptionDefaults.Settings with { Path = "custom/sub", Domains = ["sub.example.test"], Title = "Legacy" };
        var current = new SubscriptionState { Current = settings };
        services.AddSingleton(current);
        services.AddSingleton(PanelDefaults.Settings);
        services.AddPersonalFeed();
    }

    private sealed record Exchange(int Status, string Tag, string Body)
    {
        public override string ToString() => nameof(Exchange);
    }

    private sealed record IndexResponse(PersonalManifest Manifest, string Tag);

    private sealed class Reader
    {
        private readonly Bench _bench;
        private readonly Guid _subscription;
        private readonly string _token;
        private readonly string _hardware;
        private readonly string _key;
        private readonly SubscriptionSettings _settings;

        /// <summary>
        /// ctor
        /// </summary>
        public Reader(
            Bench bench,
            Guid subscription,
            string token,
            string hardware,
            string? key = null)
        {
            _bench = bench;
            _subscription = subscription;
            _token = token;
            _hardware = hardware;
            _key = key ?? NewKey();
            _settings = bench.Services.GetRequiredService<SubscriptionState>().Current;
            Root = SubscriptionAnswer.PersonalRoot(_settings, subscription);
        }

        public string Root { get; }

        internal void Authorize(HttpRequest request)
        {
            request.Headers.Authorization = "Bearer " + _token;
            request.Headers[SubscriptionAnswer.DeviceHeader] = _hardware;
            request.Headers["X-AmneziaGeo-Installation"] = _key;
        }

        public async Task<IndexResponse> IndexAsync(
            CancellationToken ct,
            bool enroll = false,
            AccessProtocol? protocol = null)
        {
            var query = PersonalSelection.Query(protocol);
            var url = Root + "?" + query;
            var result = await SendAsync(ct, url, enroll: enroll).ConfigureAwait(false);
            Assert.Equal(200, result.Status);
            var signed = JsonSerializer.Deserialize<FederationSignedMessage>(result.Body, FederationProtocol.Json);
            Assert.NotNull(signed);
            using var scope = _bench.Scopes.CreateScope();
            var servers = scope.ServiceProvider.GetRequiredService<FederationStore>();
            var identity = await servers.GetSigningIdentityAsync(ct).ConfigureAwait(false);
            var key = FederationSignatures.PublicKey(identity);
            var verifier = ActivatorUtilities.CreateInstance<FederationSignatures>(scope.ServiceProvider);
            var bytes = verifier.ReadPublicKey(key);
            Assert.NotNull(bytes);
            var manifest = verifier.VerifyDocument<PersonalManifest>(signed, bytes, 1_048_576);
            Assert.NotNull(manifest);
            Assert.Equal(identity.ServerId, signed.SenderId);
            Assert.Equal(signed.SenderId, manifest.Issuer);
            Assert.Equal(key, manifest.SigningKey);
            Assert.Equal(PersonalManifest.Usage, manifest.Purpose);
            Assert.Equal(_subscription, manifest.Subscription);
            Assert.Equal(2, manifest.Format);
            var raw = Base64Url.DecodeFromChars(signed.Payload);
            var json = Encoding.UTF8.GetString(raw);
            Assert.False(json.Contains(_token, StringComparison.Ordinal));
            Assert.False(json.Contains(_key, StringComparison.Ordinal));
            Assert.False(json.Contains(_hardware, StringComparison.Ordinal));
            Assert.False(json.Contains("vless://", StringComparison.Ordinal));
            var revision = SubscriptionAnswer.Revision(result.Body);
            var tag = $"\"{revision}\"";
            Assert.Equal(tag, result.Tag);
            return new IndexResponse(manifest, tag);
        }

        public Task<Exchange> ConfirmAsync(
            IndexResponse version,
            CancellationToken ct,
            AccessProtocol? protocol = null)
        {
            var query = PersonalSelection.Query(protocol);
            var url = Root + "/applied?" + query;
            return SendAsync(ct, url, method: "POST", ack: version);
        }

        public async Task<Exchange> SendAsync(
            CancellationToken ct,
            string? url = null,
            string method = "GET",
            string? tag = null,
            bool enroll = false,
            bool secure = true,
            bool duplicate = false,
            string host = "sub.example.test",
            IndexResponse? ack = null)
        {
            var context = new DefaultHttpContext { RequestServices = _bench.Services, RequestAborted = ct };
            var request = context.Request;
            request.Method = method;
            request.Scheme = secure ? "https" : "http";
            request.Host = new HostString(host);
            var path = url ?? Root + "?format=mixed";
            var parts = path.Split('?');
            request.Path = parts[0];
            var query = "?" + parts[1];
            request.QueryString = new QueryString(query);
            Authorize(request);
            var headers = request.Headers;
            if (duplicate)
            {
                headers.Append(SubscriptionAnswer.DeviceHeader, "extra");
            }

            if (enroll)
            {
                var bytes = Encoding.UTF8.GetBytes("Ноутбук");
                headers["X-AmneziaGeo-Device-Name"] = Base64Url.EncodeToString(bytes);
            }

            if (tag is not null)
            {
                headers.IfNoneMatch = tag;
            }

            if (ack is not null)
            {
                headers.IfMatch = ack.Tag;
                headers["X-AmneziaGeo-Version"] = ack.Manifest.Version.ToString(CultureInfo.InvariantCulture);
            }

            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            await SubscriptionAnswer.WriteAsync(context, _settings, _bench.Scopes).ConfigureAwait(false);
            var response = context.Response;
            var data = buffer.ToArray();
            var body = Encoding.UTF8.GetString(data);
            var etag = response.Headers.ETag.ToString();
            Assert.False(response.Headers.ContainsKey("Profile-Title"));
            return new Exchange(response.StatusCode, etag, body);
        }
    }
}
