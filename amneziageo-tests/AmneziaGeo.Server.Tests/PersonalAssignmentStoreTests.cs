using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalAssignmentStoreTests
{
    [Fact]
    public async Task TemplatePreviewAndApplicationAgreeAcrossOwnersWithoutDuplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var store = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var home = AddOwner(db, "home");
        var office = AddOwner(db, "office");
        var laptop = AddDevice(db, home, "winlp");
        var phone = AddDevice(db, home, "poco");
        var other = AddDevice(db, office, "ubuntu");
        var server = Guid.NewGuid();
        var inbound = Guid.NewGuid();
        var interfaceId = inbound.ToString("D");
        var awg = new AccessInterface(server, AccessProtocol.Awg, "1");
        var xray = new AccessInterface(server, AccessProtocol.Xray, interfaceId);
        var draft = new InterfaceSelection[] { new(awg, 0), new(xray, 1) };
        var exclusion = new PersonalOverrideEntity
        {
            OwnerId = office.Id,
            ServerId = server,
            InterfaceId = interfaceId,
            Protocol = AccessProtocol.Xray,
            Excluded = true,
        };
        db.PersonalOverrides.Add(exclusion);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var offline = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(offline, active);
        var proposed = await store.PreviewAsync(null, draft, signals, ct).ConfigureAwait(false);
        var preview = proposed.Profiles;
        Assert.Equal(5, preview.Count);
        Assert.All(preview, row => Assert.Equal(AssignmentAction.Create, row.Plan.Action));
        Assert.DoesNotContain(preview, row => row.Plan.DeviceId == other.Id && row.Plan.Target == xray);
        var written = await db.PersonalProfiles.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, written);

        var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var first = await store.ApplyTemplateAsync(proposed, signals, ct).ConfigureAwait(false);
            var actual = first.Select(item => item.Plan).OrderBy(item => item.OwnerId).ToArray();
            var expected = preview.Select(item => item.Plan).OrderBy(item => item.OwnerId).ToArray();
            Assert.Equal(expected, actual);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => store.ApplyTemplateAsync(proposed, signals, ct))
                .ConfigureAwait(false);
            var refreshed = await store.PreviewAsync(null, draft, signals, ct).ConfigureAwait(false);
            var again = await store.ApplyTemplateAsync(refreshed, signals, ct).ConfigureAwait(false);
            Assert.Equal(first, again);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        db.ChangeTracker.Clear();
        var profiles = await db.PersonalProfiles.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        Assert.Equal(5, profiles.Count);
        Assert.Contains(profiles, p => p.DeviceId == laptop.Id && p.Protocol == AccessProtocol.Xray);
        Assert.Contains(profiles, p => p.DeviceId == phone.Id && p.Protocol == AccessProtocol.Xray);
        Assert.All(profiles, p =>
        {
            Assert.True(p.Allowed);
            Assert.False(p.Provisioned);
            Assert.Equal(1, p.Generation);
        });
    }

    [Fact]
    public async Task OfflineRevocationBlocksDeliveryAndRestoresOnlyWithFreshProvisioning()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var store = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var owner = AddOwner(db, "home");
        var device = AddDevice(db, owner, "winlp");
        var server = Guid.NewGuid();
        var template = new PersonalTemplateTargetEntity { ServerId = server, InterfaceId = "1" };
        var profile = new PersonalProfileEntity
        {
            DeviceId = device.Id,
            ServerId = server,
            InterfaceId = "1",
            Generation = 7,
            Provisioned = true,
            Allowed = true,
            BindingId = "421",
        };
        db.PersonalTemplateTargets.Add(template);
        db.PersonalProfiles.Add(profile);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var offline = new HashSet<Guid> { server };
        var active = new HashSet<Guid> { profile.Id };
        var signals = new AssignmentSignals(offline, active);
        var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            device.Allowed = false;
            var result = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            var revoke = Assert.Single(result);
            Assert.Equal(AssignmentAction.Revoke, revoke.Plan.Action);
            Assert.True(revoke.Plan.Active);
            Assert.True(revoke.Plan.Queued);
            Assert.False(profile.Allowed);
            Assert.True(profile.Provisioned);
            Assert.Equal(8, profile.Generation);
            var retry = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            Assert.Equal(result, retry);

            device.Allowed = true;
            var restored = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            var replacement = Assert.Single(restored);
            Assert.Equal(AssignmentAction.Create, replacement.Plan.Action);
            Assert.Equal(profile.Id, replacement.ProfileId);
            Assert.Equal(9, replacement.Generation);
            Assert.False(profile.Provisioned);
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
        }

        db.ChangeTracker.Clear();
        var previous = await db.PersonalProfiles.SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(7, previous.Generation);
        Assert.True(previous.Allowed);
        Assert.True(previous.Provisioned);
    }

    [Fact]
    public async Task EmptyTemplateRejectsDuplicatePrioritiesBeforeFirstOwner()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var store = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var server = Guid.NewGuid();
        var first = new AccessInterface(server, AccessProtocol.Awg, "1");
        var second = new AccessInterface(server, AccessProtocol.Awg, "2");
        var draft = new InterfaceSelection[] { new(first, 0), new(second, 0) };
        var offline = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(offline, active);
        await Assert.ThrowsAsync<ArgumentException>(() => store.PreviewAsync(null, draft, signals, ct))
            .ConfigureAwait(false);
    }

    [Fact]
    public async Task ChangedDeviceListRequiresNewPreviewAndOtherTemplatesStayUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var store = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var template = new ClientTemplate { Name = "home" };
        var added = await bench.Templates.AddAsync(template, ct).ConfigureAwait(false);
        Assert.True(added.IsOk, added.Message);
        var templateId = added.Record!.Id;
        var home = AddOwner(db, "user");
        home.TemplateId = templateId;
        var neighbor = AddOwner(db, "user");
        var first = AddDevice(db, home, "tablet");
        AddDevice(db, neighbor, "tablet");
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var server = Guid.NewGuid();
        var awg = new AccessInterface(server, AccessProtocol.Awg, "1");
        var draft = new InterfaceSelection[] { new(awg, 0) };
        var offline = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(offline, active);
        var preview = await store.PreviewAsync(templateId, draft, signals, ct).ConfigureAwait(false);
        var initial = Assert.Single(preview.Profiles);
        Assert.Equal(first.Id, initial.Plan.DeviceId);
        var second = AddDevice(db, home, "phone");
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => store.ApplyTemplateAsync(preview, signals, ct))
                .ConfigureAwait(false);
            var targets = await db.PersonalTemplateTargets.AnyAsync(ct).ConfigureAwait(false);
            var profiles = await db.PersonalProfiles.AnyAsync(ct).ConfigureAwait(false);
            Assert.False(targets);
            Assert.False(profiles);
            var current = await store.PreviewAsync(templateId, draft, signals, ct).ConfigureAwait(false);
            var actual = await store.ApplyTemplateAsync(current, signals, ct).ConfigureAwait(false);
            Assert.Equal(2, actual.Count);
            Assert.All(actual, p => Assert.Equal(home.Id, p.Plan.OwnerId));
            Assert.Contains(actual, p => p.Plan.DeviceId == second.Id);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        var untouched = await store.PreviewAsync(null, draft, signals, ct).ConfigureAwait(false);
        Assert.Empty(untouched.Original);
        var extra = Assert.Single(untouched.Profiles);
        Assert.Equal(neighbor.Id, extra.Plan.OwnerId);
        Assert.Equal(AssignmentAction.Create, extra.Plan.Action);
    }

    [Fact]
    public async Task PriorityAndRevocationStayPendingAcrossRetriesAndIgnoreStaleReplies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var db = bench.Db;
        var store = bench.Services.GetRequiredService<PersonalAssignmentStore>();
        var owner = AddOwner(db, "home");
        AddDevice(db, owner, "winlp");
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        var server = Guid.NewGuid();
        var target = new AccessInterface(server, AccessProtocol.Awg, "11");
        var draft = new InterfaceSelection[] { new(target, 0) };
        var offline = new HashSet<Guid>();
        var active = new HashSet<Guid>();
        var signals = new AssignmentSignals(offline, active);
        var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var created = await ApplyAsync(draft).ConfigureAwait(false);
            var first = Assert.Single(created);
            var id = first.ProfileId!.Value;
            var confirmed = await store.ConfirmAsync(id, 1, AssignmentAction.Create, "75", ct).ConfigureAwait(false);
            Assert.True(confirmed);
            var repeated = await store.ConfirmAsync(id, 1, AssignmentAction.Create, "76", ct).ConfigureAwait(false);
            Assert.False(repeated);

            var change = new InterfaceSelection[] { new(target, 1) };
            offline.Add(server);
            var changed = await ApplyAsync(change).ConfigureAwait(false);
            var update = Assert.Single(changed);
            Assert.Equal(AssignmentAction.Update, update.Plan.Action);
            Assert.True(update.Plan.Queued);
            Assert.Equal(2, update.Generation);
            db.ChangeTracker.Clear();
            var retry = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            Assert.Equal(changed, retry);
            offline.Clear();
            var ready = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            var resumed = Assert.Single(ready);
            Assert.False(resumed.Plan.Queued);
            Assert.Equal(id, resumed.ProfileId);
            var applied = await store.ConfirmAsync(id, 2, AssignmentAction.Update, null, ct).ConfigureAwait(false);
            Assert.True(applied);
            var unchanged = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            var retained = Assert.Single(unchanged);
            Assert.Equal(AssignmentAction.Keep, retained.Plan.Action);
            var stored = await db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
            Assert.Equal("75", stored.BindingId);

            var empty = Array.Empty<InterfaceSelection>();
            var removed = await ApplyAsync(empty).ConfigureAwait(false);
            var revoke = Assert.Single(removed);
            Assert.Equal(AssignmentAction.Revoke, revoke.Plan.Action);
            var restored = await ApplyAsync(draft).ConfigureAwait(false);
            var replacement = Assert.Single(restored);
            Assert.Equal(4, replacement.Generation);
            Assert.Equal(id, replacement.ProfileId);
            var stale = await store.ConfirmAsync(id, 3, AssignmentAction.Revoke, null, ct).ConfigureAwait(false);
            Assert.False(stale);
            var canceled = await ApplyAsync(empty).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            var again = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            Assert.Equal(canceled, again);
            var late = await store.ConfirmAsync(id, 4, AssignmentAction.Create, "77", ct).ConfigureAwait(false);
            Assert.False(late);
            var disabled = await store.ConfirmAsync(id, 5, AssignmentAction.Revoke, null, ct).ConfigureAwait(false);
            Assert.True(disabled);
            var final = await store.ReconcileAsync(owner.Id, signals, ct).ConfigureAwait(false);
            Assert.Empty(final);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }

        var saved = await db.PersonalProfiles.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.False(saved.Allowed);
        Assert.False(saved.Provisioned);
        Assert.Null(saved.BindingId);

        async Task<IReadOnlyList<PlannedProfile>> ApplyAsync(IReadOnlyList<InterfaceSelection> selection)
        {
            var preview = await store.PreviewAsync(null, selection, signals, ct).ConfigureAwait(false);
            return await store.ApplyTemplateAsync(preview, signals, ct).ConfigureAwait(false);
        }
    }

    private static PersonalOwnerEntity AddOwner(AppDbContext db, string name)
    {
        var owner = new PersonalOwnerEntity { Name = name };
        db.PersonalOwners.Add(owner);
        return owner;
    }

    private static PersonalDeviceEntity AddDevice(
        AppDbContext db,
        PersonalOwnerEntity owner,
        string name)
    {
        var device = new PersonalDeviceEntity
        {
            OwnerId = owner.Id,
            HardwareHash = name,
            Name = name,
            Allowed = true,
        };
        db.PersonalDevices.Add(device);
        return device;
    }
}
