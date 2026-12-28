using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalSubscriptionConstraintsTests
{
    private const int UniqueConstraint = 2067;
    private const int PrimaryKeyConstraint = 1555;

    [Fact]
    public async Task OwnersHaveOneSubscriptionEachAndCannotShareTokens()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var first = new PersonalOwnerEntity { Name = "home" };
        var second = new PersonalOwnerEntity { Name = "work" };
        db.PersonalOwners.AddRange(first, second);
        var subscription = Subscription(first.Id, "first");
        db.PersonalSubscriptions.Add(subscription);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var sameKey = new PersonalOwnerEntity { Id = first.Id, Name = "other" };
        await RejectDuplicateAsync(db, sameKey, ct, PrimaryKeyConstraint).ConfigureAwait(false);
        var sameOwner = Subscription(first.Id, "second");
        await RejectDuplicateAsync(db, sameOwner, ct).ConfigureAwait(false);
        var sameToken = Subscription(second.Id, subscription.TokenHash);
        await RejectDuplicateAsync(db, sameToken, ct).ConfigureAwait(false);
        var original = await db.PersonalSubscriptions.SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(subscription.Id, original.Id);
    }

    [Fact]
    public async Task OwnersCanShareHardwareAndInterfacesButNotProvisionedBindings()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var first = new PersonalOwnerEntity { Name = "home" };
        var second = new PersonalOwnerEntity { Name = "work" };
        db.PersonalOwners.AddRange(first, second);
        var home = Device(first.Id);
        var work = Device(second.Id);
        db.PersonalDevices.AddRange(home, work);
        var server = Guid.NewGuid();
        var homeProfile = Profile(home.Id, server, "1", "101");
        var workProfile = Profile(work.Id, server, "1", "102");
        db.PersonalProfiles.AddRange(homeProfile, workProfile);
        var exception = Override(first.Id, server);
        db.PersonalOverrides.Add(exception);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var sameHardware = Device(first.Id);
        await RejectDuplicateAsync(db, sameHardware, ct).ConfigureAwait(false);
        var sameOverride = Override(first.Id, server);
        sameOverride.Excluded = true;
        await RejectDuplicateAsync(db, sameOverride, ct, PrimaryKeyConstraint).ConfigureAwait(false);
        var duplicate = Profile(home.Id, server, "1", "103");
        await RejectDuplicateAsync(db, duplicate, ct).ConfigureAwait(false);
        var reused = Profile(work.Id, server, "2", "101");
        await RejectDuplicateAsync(db, reused, ct).ConfigureAwait(false);
        var profiles = await db.PersonalProfiles.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, profiles);
    }

    [Fact]
    public async Task DefaultAndNamedTemplatesEachAcceptAnInterfaceOnlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var draft = new ClientTemplate { Name = "home" };
        var created = await bench.Templates.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var templateId = created.Record!.Id;
        var server = Guid.NewGuid();
        var shared = Target(null, server);
        var own = Target(templateId, server);
        bench.Db.PersonalTemplateTargets.AddRange(shared, own);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);

        var defaultDuplicate = Target(null, server);
        await RejectDuplicateAsync(bench.Db, defaultDuplicate, ct).ConfigureAwait(false);
        var namedDuplicate = Target(templateId, server);
        await RejectDuplicateAsync(bench.Db, namedDuplicate, ct).ConfigureAwait(false);
    }

    [Fact]
    public async Task PersonalOwnerProtectsItsTemplateIndependentlyOfLegacyClients()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var endpoint = ConfigDefaults.Fresh("awg1");
        var added = await bench.Configs.AddAsync(endpoint, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var client = ClientDefaults.Fresh(added.Record!.Id, "office");
        var old = await bench.Clients.AddAsync(client, ct).ConfigureAwait(false);
        Assert.True(old.IsOk, old.Message);
        var draft = new ClientTemplate { Name = "personal" };
        var created = await bench.Templates.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var templateId = created.Record!.Id;
        var owner = new PersonalOwnerEntity { Name = client.Name, TemplateId = templateId };
        bench.Db.PersonalOwners.Add(owner);
        await bench.Db.SaveChangesAsync(ct).ConfigureAwait(false);

        var refused = await bench.Templates.RemoveAsync(templateId, ct).ConfigureAwait(false);
        Assert.Equal(TemplateOutcome.InUse, refused.Outcome);
        Assert.Equal("template-in-use", refused.Code);
        var saved = await bench.Clients.SubscribedAsync(client.SubscriptionId, ct).ConfigureAwait(false);
        var original = Assert.Single(saved);
        Assert.Equal(old.Record!.Id, original.Id);
        Assert.Null(original.TemplateId);
    }

    private static PersonalSubscriptionEntity Subscription(Guid owner, string hash) =>
        new() { OwnerId = owner, TokenHash = hash, ProtectedToken = "test" };

    private static PersonalDeviceEntity Device(Guid owner) =>
        new() { OwnerId = owner, Name = "laptop", HardwareHash = "device-digest" };

    private static PersonalTemplateTargetEntity Target(long? template, Guid server) =>
        new() { TemplateId = template, ServerId = server, Protocol = AccessProtocol.Awg, InterfaceId = "1" };

    private static PersonalOverrideEntity Override(Guid owner, Guid server) =>
        new() { OwnerId = owner, ServerId = server, Protocol = AccessProtocol.Awg, InterfaceId = "1" };

    private static PersonalProfileEntity Profile(
        Guid device,
        Guid server,
        string target,
        string binding) =>
        new()
        {
            DeviceId = device, ServerId = server, Protocol = AccessProtocol.Awg, InterfaceId = target,
            BindingId = binding, Generation = 1, Allowed = true, Provisioned = true
        };

    private static async Task RejectDuplicateAsync(
        AppDbContext db,
        object duplicate,
        CancellationToken ct,
        int code = UniqueConstraint)
    {
        db.ChangeTracker.Clear();
        db.Add(duplicate);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct)).ConfigureAwait(false);
        var sqlite = Assert.IsType<SqliteException>(failure.InnerException);
        Assert.Equal(code, sqlite.SqliteExtendedErrorCode);
        db.ChangeTracker.Clear();
    }
}
