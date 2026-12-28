using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalSubscriptionMigrationTests
{
    private const string Previous = "20261228120000_BalanceLimits";
    private const string Upgrade = "20261228130000_PersonalSubscriptions";
    private const string SharedId = "Shared_Legacy-Feed";

    [Fact]
    public async Task FreshDatabaseStartsWithoutOwnersOrPendingModelChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        await CheckModelAsync(bench.Db, ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task SharedFeedKeepsBothProtocolsAndDeviceLimitsAfterUpgradeAndReopen()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var settings = PanelDefaults.Settings with { NameTemplate = "office-{CLIENT}" };
        await bench.Panel.SeedAsync(settings, ct).ConfigureAwait(false);
        var endpoint = ConfigDefaults.Fresh("awg1") with { Host = "vpn.example.net" };
        var added = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var config = added.Record!;
        var draft = ClientDefaults.Fresh(config.Id, "office") with { SubscriptionId = SharedId, DailyLimit = 1024 };
        var created = await bench.Clients.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var awg = created.Record!;
        var text = ClientText.Text(config, awg);
        var binding = await AddXrayAsync(bench.Db, ct).ConfigureAwait(false);
        var feed = SubscriptionDefaults.Settings with { IsEnabled = true, Domains = ["sub.example"] };
        var feeds = new SubscriptionStore(bench.Db);
        await feeds.SaveAsync(feed, ct).ConfigureAwait(false);
        var url = SubscriptionAnswer.Address(feed, settings, true, "vpn.example.net", config, SharedId);
        var mixedUrl = SubscriptionAnswer.XrayAddress(feed, settings, true, "vpn.example.net", SharedId, mixed: true);
        Assert.NotEmpty(url);
        Assert.NotEmpty(mixedUrl);
        var issuer = new FederationStore(bench.Db);
        var identity = await issuer.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var key = FederationSignatures.PublicKey(identity);
        var subscription = LinkedProfileAccess.Subscription(identity.ServerId, SharedId);
        var credential = SubscriptionAnswer.ConfigRevision(binding.Client.Credential);
        var ticket = new XrayHelloTicket(
            XrayHelloLinks.Purpose,
            "https://sub.example/api/hello",
            key,
            binding.InterfaceId,
            binding.Id,
            "legacy-variant",
            subscription,
            credential);
        var document = FederationSignatures.SignDocument(identity, ticket);

        var legacy = await LegacyDatabase.FromAsync(bench.Db, Previous).ConfigureAwait(false);
        await using (legacy.ConfigureAwait(false))
        {
            await legacy.MigrateAsync(Upgrade).ConfigureAwait(false);
            await legacy.MigrateAsync().ConfigureAwait(false);
            await legacy.Db.Database.CloseConnectionAsync().ConfigureAwait(false);
            var source = new SqliteConnectionStringBuilder { DataSource = legacy.DatabasePath, Pooling = false };
            var connectionString = source.ToString();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connectionString).Options;
            var reopened = new AppDbContext(options);
            await using (reopened.ConfigureAwait(false))
            {
                await reopened.Database.MigrateAsync(ct).ConfigureAwait(false);
                await CheckModelAsync(reopened, ct).ConfigureAwait(false);
                var panel = await reopened.Panel.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
                Assert.Equal(settings.NameTemplate, panel.NameTemplate);
                Assert.Equal("{HOST}-{CLIENT}", panel.SubscriptionNameTemplate);

                var clients = new ClientStore(reopened);
                var members = await clients.SubscribedAsync(SharedId, ct).ConfigureAwait(false);
                var saved = Assert.Single(members);
                Assert.Equal(awg.Id, saved.Id);
                Assert.Equal(awg.PublicKey, saved.PublicKey);
                Assert.Equal(awg.DailyLimit, saved.DailyLimit);
                var configs = new ConfigStore(reopened);
                var savedConfig = await configs.FindAsync(saved.ConfigId, ct).ConfigureAwait(false);
                Assert.NotNull(savedConfig);
                var savedText = ClientText.Text(savedConfig, saved);
                Assert.Equal(text, savedText);
                var panels = new PanelStore(reopened);
                var restoredSettings = await panels.ReadAsync(ct).ConfigureAwait(false);
                var restoredFeeds = new SubscriptionStore(reopened);
                var restoredFeed = await restoredFeeds.ReadAsync(ct).ConfigureAwait(false);
                var restoredUrl = SubscriptionAnswer.Address(
                    restoredFeed, restoredSettings, true, "vpn.example.net", savedConfig, saved.SubscriptionId);
                Assert.Equal(url, restoredUrl);

                var xray = await reopened.XrayConfigurations.AsNoTracking().Include(row => row.Client)
                    .SingleAsync(ct).ConfigureAwait(false);
                Assert.Equal(binding.Id, xray.Id);
                Assert.Equal(binding.InterfaceId, xray.InterfaceId);
                Assert.Equal(binding.ClientId, xray.ClientId);
                Assert.True(xray.Ready);
                Assert.Equal(SharedId, xray.Client.SubscriptionId);
                Assert.Equal(binding.Client.Credential, xray.Client.Credential);
                var restoredMixed = SubscriptionAnswer.XrayAddress(
                    restoredFeed, restoredSettings, true, "vpn.example.net", xray.Client.SubscriptionId, mixed: true);
                Assert.Equal(mixedUrl, restoredMixed);
                var restoredIssuer = new FederationStore(reopened);
                var restoredIdentity = await restoredIssuer.GetSigningIdentityAsync(ct).ConfigureAwait(false);
                var restoredKey = FederationSignatures.PublicKey(restoredIdentity);
                var logger = NullLogger<FederationSignatures>.Instance;
                var signatures = new FederationSignatures(logger);
                var publicKey = signatures.ReadPublicKey(restoredKey);
                Assert.NotNull(publicKey);
                var verified = signatures.VerifyDocument<XrayHelloTicket>(document, publicKey, XrayHelloLinks.MaxTicketBytes);
                Assert.NotNull(verified);
                var restoredSubscription = LinkedProfileAccess.Subscription(restoredIdentity.ServerId, xray.Client.SubscriptionId);
                var restoredCredential = SubscriptionAnswer.ConfigRevision(xray.Client.Credential);
                Assert.Equal(xray.Id, verified.Profile);
                Assert.Equal(xray.InterfaceId, verified.Node);
                Assert.Equal(restoredSubscription, verified.Subscription);
                Assert.Equal(restoredCredential, verified.Credential);
                var policy = await reopened.XrayClientPolicies.SingleAsync(ct).ConfigureAwait(false);
                Assert.Equal(binding.ClientId, policy.ClientId);
                Assert.Equal(2, policy.LimitHwid);
                var device = await reopened.XrayDevices.SingleAsync(ct).ConfigureAwait(false);
                Assert.Equal(binding.ClientId, device.ClientId);
                Assert.Equal("legacy-device-digest", device.DeviceHash);
            }
        }
    }

    private static async Task CheckModelAsync(AppDbContext db, CancellationToken ct)
    {
        var owners = await db.PersonalOwners.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        Assert.Empty(owners);
        var pending = db.Database.HasPendingModelChanges();
        Assert.False(pending);
    }

    private static async Task<XrayConfigurationEntity> AddXrayAsync(AppDbContext db, CancellationToken ct)
    {
        var inbound = new XrayInterfaceEntity
        {
            Id = Guid.NewGuid(), PanelId = "local", Tag = "legacy-inbound", Managed = true
        };
        var account = new XrayClientEntity
        {
            Id = Guid.NewGuid(), PanelId = inbound.PanelId, Name = "office", ProviderEmail = "legacy",
            SubscriptionId = SharedId, Credential = "legacy-protected-credential"
        };
        var binding = new XrayConfigurationEntity
        {
            Id = Guid.NewGuid(), ClientId = account.Id, Client = account, InterfaceId = inbound.Id, Ready = true
        };
        var policy = new XrayClientPolicyEntity { ClientId = account.Id, Enabled = true, LimitHwid = 2 };
        var device = new XrayDeviceEntity { ClientId = account.Id, DeviceHash = "legacy-device-digest" };
        db.XrayInterfaces.Add(inbound);
        db.XrayConfigurations.Add(binding);
        db.XrayClientPolicies.Add(policy);
        db.XrayDevices.Add(device);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return binding;
    }
}
