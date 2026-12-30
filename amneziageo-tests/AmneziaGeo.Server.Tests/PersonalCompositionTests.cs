using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalCompositionTests
{
    private static readonly Guid Owner = Guid.Parse("88888888-0000-0000-0000-000000000001");
    private static readonly Guid Local = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid Remote = Guid.Parse("22222222-0000-0000-0000-000000000002");
    private static readonly Guid LaptopId = Guid.Parse("33333333-0000-0000-0000-000000000003");
    private static readonly Guid PhoneId = Guid.Parse("44444444-0000-0000-0000-000000000004");
    private static readonly AccessDevice Laptop = new(LaptopId, true);
    private static readonly AccessDevice Phone = new(PhoneId, true);
    private static readonly AccessInterface Home = new(Local, AccessProtocol.Awg, "7");
    private static readonly AccessInterface Office = new(Remote, AccessProtocol.Awg, "7");
    private static readonly AccessInterface Proxy = new(Remote, AccessProtocol.Xray, "10101010-0000-0000-0000-00000000abcd");
    private static readonly InterfaceSelection Primary = new(Home, 0);
    private static readonly InterfaceSelection Reserve = new(Proxy, 1);
    private static readonly InterfaceSelection Additional = new(Office);
    private static readonly IPersonalComposition Planner = new PersonalComposition();

    [Fact]
    public void SameInterfaceNumberOnSeparateServersBelongsToEachAllowedDevice()
    {
        var request = Sample() with
        {
            Template = [Additional, Primary, Reserve, Primary],
            Devices = [Phone, Laptop, Phone],
        };
        var first = Planner.Plan(request);
        var reordered = request with { Template = [Primary, Reserve, Additional], Devices = [Laptop, Phone] };
        var second = Planner.Plan(reordered);
        Assert.Equal<AssignmentPlan>(first, second);

        var requested = first.Select(item => (item.DeviceId, item.Target)).ToArray();
        var expected = new[]
        {
            (Laptop.DeviceId, Home), (Laptop.DeviceId, Proxy), (Laptop.DeviceId, Office),
            (Phone.DeviceId, Home), (Phone.DeviceId, Proxy), (Phone.DeviceId, Office),
        };
        Assert.Equal(expected, requested);
        Assert.All(first, item =>
        {
            Assert.Equal(Owner, item.OwnerId);
            Assert.Equal(AssignmentAction.Create, item.Action);
            Assert.True(item.Allowed);
            Assert.False(item.Queued);
            Assert.False(item.Active);
        });
    }

    [Fact]
    public void OverridesArePerOwnerAndApplyToBothTemplates()
    {
        var personal = Sample() with { Included = [Additional], Excluded = [Proxy] };
        var otherId = Guid.Parse("88888888-0000-0000-0000-000000000002");
        var other = personal with { OwnerId = otherId, Included = [], Excluded = [Home] };
        var changed = personal with { Template = [Reserve] };
        var original = Planner.Plan(personal);
        var neighbor = Planner.Plan(other);
        var revised = Planner.Plan(changed);
        var repeated = Planner.Plan(personal);
        Assert.Equal<AssignmentPlan>(original, repeated);
        var targets = original.Select(item => item.Target).ToArray();
        var expected = new[] { Home, Office };
        Assert.Equal(expected, targets);
        var independent = Assert.Single(neighbor);
        Assert.Equal(otherId, independent.OwnerId);
        Assert.Equal(Proxy, independent.Target);
        var retained = Assert.Single(revised);
        Assert.Equal(Office, retained.Target);
    }

    [Fact]
    public void PriorityChangesOnAnActiveProfileDoNotCreateAnotherProfile()
    {
        var current = new CurrentAssignment(Laptop.DeviceId, Home, 0, Active: true);
        var existing = new CurrentAssignment(Laptop.DeviceId, Proxy, 1);
        var neutral = new InterfaceSelection(Home);
        var request = Sample() with { Current = [current, existing], Included = [neutral] };
        var plan = Planner.Plan(request);
        var update = Assert.Single(plan, item => item.Target == Home);
        Assert.Equal(AssignmentAction.Update, update.Action);
        Assert.True(update.Active);
        Assert.Null(update.Priority);
        var applied = current with { Priority = null };
        var next = request with { Current = [applied, existing] };
        var repeated = Planner.Plan(next);
        Assert.All(repeated, item => Assert.Equal(AssignmentAction.Keep, item.Action));
    }

    [Fact]
    public void AssignedPriorityStaysOnItsDeviceBeforeAndAfterEnrollment()
    {
        var prepared = Laptop with { Prepared = true };
        var pinned = new CurrentAssignment(LaptopId, Office) { Adopted = true };
        var ranked = Additional with { Priority = 2 };
        var request = Sample() with
        {
            Devices = [prepared, Phone],
            Current = [pinned],
            AdoptedPriorities = [ranked],
        };
        var plan = Planner.Plan(request);
        var extra = Assert.Single(plan, item => item.Target == Office);
        Assert.Equal(LaptopId, extra.DeviceId);
        Assert.Equal(2, extra.Priority);
        Assert.Equal(AssignmentAction.Update, extra.Action);
        var applied = pinned with { Priority = 2 };
        var refresh = request with { Devices = [Laptop, Phone], Current = [applied], AdoptedPriorities = null };
        var next = Planner.Plan(refresh);
        var retained = Assert.Single(next, item => item.Target == Office);
        Assert.Equal(AssignmentAction.Keep, retained.Action);
        Assert.Equal(2, retained.Priority);
        var conflict = ranked with { Priority = 0 };
        var duplicate = refresh with { AdoptedPriorities = [conflict] };
        Assert.Throws<ArgumentException>(() => Planner.Plan(duplicate));
        var cleared = refresh with { AdoptedPriorities = [] };
        var reset = Planner.Plan(cleared);
        var neutral = Assert.Single(reset, item => item.Target == Office);
        Assert.True(neutral.Allowed);
        Assert.Null(neutral.Priority);
    }

    [Fact]
    public void ReapprovalRespectsEnrollmentAndDoesNotGrantRemovedTemplateProfiles()
    {
        var manual = new CurrentAssignment(LaptopId, Office, 1, Provisioned: false, Allowed: false)
        {
            Adopted = true,
        };
        var removed = new CurrentAssignment(LaptopId, Proxy, Provisioned: false, Allowed: false);
        var prepared = Laptop with { Prepared = true };
        var request = Sample() with
        {
            Template = [],
            Devices = [prepared, Phone],
            Current = [manual, removed],
        };
        var waiting = Planner.Plan(request);
        Assert.Empty(waiting);
        var disabled = request with { Enabled = false, Devices = [Laptop, Phone] };
        var blocked = Planner.Plan(disabled);
        Assert.Empty(blocked);
        var denied = Laptop with { Allowed = false };
        var revoked = request with { Devices = [denied, Phone] };
        var unchanged = Planner.Plan(revoked);
        Assert.Empty(unchanged);
        var offline = new HashSet<Guid> { Remote };
        var restored = request with { Devices = [Laptop, Phone], OfflineServers = offline };
        var plans = Planner.Plan(restored);
        var plan = Assert.Single(plans);
        Assert.Equal(LaptopId, plan.DeviceId);
        Assert.Equal(Office, plan.Target);
        Assert.Equal(1, plan.Priority);
        Assert.True(plan.Queued);
        Assert.Equal(AssignmentAction.Create, plan.Action);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReapprovalIgnoresPastRanksOnRevokedDevices(bool historyFirst)
    {
        var retained = historyFirst ? Phone : Laptop;
        var previous = historyFirst ? Laptop : Phone;
        var revoked = previous with { Allowed = false };
        var deleted = Proxy with { InterfaceId = "10101010-0000-0000-0000-00000000abce" };
        var history = Withdrawn(revoked.DeviceId, deleted, 0);
        var stale = Withdrawn(revoked.DeviceId, Office, 1);
        var main = Withdrawn(retained.DeviceId, Proxy, 0);
        var first = Withdrawn(retained.DeviceId, Home, 1);
        var second = Withdrawn(retained.DeviceId, Office, 2);
        var request = Sample() with
        {
            Template = [],
            Devices = [revoked, retained],
            Current = [history, stale, second, first, main],
        };

        var plans = Planner.Plan(request);
        var expected = new[] { (Proxy, (int?)0), (Home, (int?)1), (Office, (int?)2) };
        var actual = plans.Select(plan => (plan.Target, plan.Priority)).ToArray();
        Assert.Equal(expected, actual);
        Assert.All(plans, plan =>
        {
            Assert.Equal(retained.DeviceId, plan.DeviceId);
            Assert.Equal(AssignmentAction.Create, plan.Action);
        });

        var pending = previous with { Prepared = true };
        var waiting = request with { Devices = [pending, retained] };
        var unchanged = Planner.Plan(waiting);
        Assert.Equal<AssignmentPlan>(plans, unchanged);

        var promoted = new InterfaceSelection(Office, 0);
        var fallback = new InterfaceSelection(Proxy, 1);
        var explicitOrder = request with { AdoptedPriorities = [promoted, fallback] };
        var revised = Planner.Plan(explicitOrder);
        var ordered = revised.Select(plan => (plan.Target, plan.Priority)).ToArray();
        var reordered = new[] { (Office, (int?)0), (Proxy, (int?)1), (Home, (int?)null) };
        Assert.Equal(reordered, ordered);

        static CurrentAssignment Withdrawn(
            Guid deviceId,
            AccessInterface target,
            int rank) =>
            new(deviceId, target, rank, Provisioned: false, Allowed: false) { Adopted = true };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReapprovalPreservesTheCurrentPriorityWhenAnOldRankWasReused(bool provisioned)
    {
        var previous = new CurrentAssignment(LaptopId, Office, 0, Provisioned: false, Allowed: false)
        {
            Adopted = true,
        };
        var active = new CurrentAssignment(PhoneId, Proxy, 0, Provisioned: provisioned) { Adopted = true };
        var request = Sample() with
        {
            Template = [],
            Devices = [Laptop, Phone],
            Current = [previous, active],
        };
        var plans = Planner.Plan(request);
        var restored = Assert.Single(plans, item => item.DeviceId == LaptopId);
        Assert.Equal(AssignmentAction.Create, restored.Action);
        Assert.Null(restored.Priority);
        var unchanged = Assert.Single(plans, item => item.DeviceId == PhoneId);
        var expected = provisioned ? AssignmentAction.Keep : AssignmentAction.Create;
        Assert.Equal(expected, unchanged.Action);
        Assert.Equal(0, unchanged.Priority);
    }

    [Fact]
    public void OfflineServerPreservesExistingAccessAndQueuesOnlyChanges()
    {
        var current = new CurrentAssignment(Laptop.DeviceId, Office, Active: true);
        var offline = new HashSet<Guid> { Remote };
        var request = Sample() with { Included = [Additional], Current = [current], OfflineServers = offline };
        var plan = Planner.Plan(request);
        var retained = Assert.Single(plan, item => item.Target == Office);
        Assert.Equal(AssignmentAction.Keep, retained.Action);
        Assert.False(retained.Queued);
        Assert.True(retained.Allowed);
        var local = Assert.Single(plan, item => item.Target == Home);
        Assert.False(local.Queued);
        var queued = Assert.Single(plan, item => item.Queued);
        Assert.Equal(Proxy, queued.Target);
        Assert.Equal(AssignmentAction.Create, queued.Action);

        var pending = new CurrentAssignment(Laptop.DeviceId, Proxy, 1, Provisioned: false);
        var retry = request with { Current = [current, pending] };
        var repeated = Planner.Plan(retry);
        Assert.Equal<AssignmentPlan>(plan, repeated);
        var online = retry with { OfflineServers = new HashSet<Guid>() };
        var ready = Planner.Plan(online);
        var create = Assert.Single(ready, item => item.Target == Proxy);
        Assert.Equal(AssignmentAction.Create, create.Action);
        Assert.False(create.Queued);
    }

    [Fact]
    public void RevocationIsImmediateWhileTheRemoteServerIsOffline()
    {
        var current = new CurrentAssignment(Laptop.DeviceId, Proxy, 1, Active: true);
        var offline = new HashSet<Guid> { Remote };
        var request = Sample() with { Template = [], Current = [current], OfflineServers = offline };
        var plan = Planner.Plan(request);
        var revoked = Assert.Single(plan);
        Assert.Equal(AssignmentAction.Revoke, revoked.Action);
        Assert.True(revoked.Queued);
        Assert.True(revoked.Active);
        Assert.False(revoked.Allowed);

        var denied = current with { Allowed = false };
        var waiting = request with { Current = [denied] };
        var retry = Planner.Plan(waiting);
        Assert.Equal<AssignmentPlan>(plan, retry);
        var removed = denied with { Provisioned = false, Active = false };
        var complete = waiting with { Current = [removed] };
        var result = Planner.Plan(complete);
        Assert.Empty(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RestoredAccessRequiresFreshProvisioning(bool provisioned)
    {
        var disabled = new CurrentAssignment(Laptop.DeviceId, Proxy, 1, Provisioned: provisioned, Allowed: false);
        var request = Sample() with { Template = [Reserve], Current = [disabled] };
        var plan = Planner.Plan(request);
        var restored = Assert.Single(plan);
        Assert.Equal(AssignmentAction.Create, restored.Action);
        Assert.True(restored.Allowed);
        Assert.Equal(disabled.DeviceId, restored.DeviceId);
        Assert.Equal(disabled.Target, restored.Target);
    }

    [Fact]
    public void DisablingAnOwnerCancelsPendingWorkAndRevokesOnlyExistingAssignments()
    {
        var attached = new CurrentAssignment(Laptop.DeviceId, Home, 0);
        var pending = new CurrentAssignment(Phone.DeviceId, Proxy, 1, Provisioned: false);
        var request = Sample() with { Devices = [Laptop, Phone], Enabled = false, Current = [attached, pending] };
        var plan = Planner.Plan(request);
        var targets = plan.Select(item => item.DeviceId).ToArray();
        var expected = new[] { Laptop.DeviceId, Phone.DeviceId };
        Assert.Equal(expected, targets);
        Assert.All(plan, item =>
        {
            Assert.Equal(AssignmentAction.Revoke, item.Action);
            Assert.False(item.Allowed);
        });
    }

    [Fact]
    public void ABlockedOrRemovedDeviceDoesNotAffectOtherDevices()
    {
        var current = new CurrentAssignment(Phone.DeviceId, Home, 0);
        var blocked = Phone with { Allowed = false };
        var request = Sample() with { Devices = [Laptop, blocked], Current = [current] };
        var plan = Planner.Plan(request);
        var removed = request with { Devices = [Laptop] };
        var second = Planner.Plan(removed);
        Assert.Equal<AssignmentPlan>(plan, second);
        var phone = Assert.Single(plan, item => item.DeviceId == Phone.DeviceId);
        Assert.Equal(AssignmentAction.Revoke, phone.Action);
        var laptop = plan.Where(item => item.DeviceId == Laptop.DeviceId).ToArray();
        Assert.NotEmpty(laptop);
        Assert.All(laptop, item => Assert.Equal(AssignmentAction.Create, item.Action));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void PrioritiesMustBeUniqueOnlyAfterOverrides(int priority)
    {
        var extra = new InterfaceSelection(Office, priority);
        var request = Sample() with { Devices = [], Included = [extra] };
        Assert.Throws<ArgumentException>(() => Planner.Plan(request));
        var replaced = priority == 0 ? Home : Proxy;
        var adjusted = request with { Devices = [Laptop], Excluded = [replaced] };
        var plan = Planner.Plan(adjusted);
        var promoted = Assert.Single(plan, item => item.Priority == priority);
        Assert.Equal(Office, promoted.Target);
        var neutral = new InterfaceSelection(Home);
        var unlimited = request with { Devices = [Laptop], Included = [neutral, Additional] };
        var result = Planner.Plan(unlimited);
        var unranked = result.Where(item => item.Priority is null).Select(item => item.Target).ToArray();
        var expected = new[] { Home, Office };
        Assert.Equal(expected, unranked);
    }

    [Theory]
    [InlineData(AccessProtocol.Awg, "0")]
    [InlineData(AccessProtocol.Awg, "07")]
    [InlineData(AccessProtocol.Awg, "-1")]
    [InlineData(AccessProtocol.Awg, "9223372036854775808")]
    [InlineData(AccessProtocol.Xray, "7")]
    [InlineData(AccessProtocol.Xray, "10101010-0000-0000-0000-00000000ABCD")]
    [InlineData(AccessProtocol.Xray, "00000000-0000-0000-0000-000000000000")]
    public void RejectsUnknownOrAmbiguousInterfaceKeys(AccessProtocol protocol, string id)
    {
        var invalid = new AccessInterface(Local, protocol, id);
        var request = Sample() with { Excluded = [invalid] };
        Assert.Throws<ArgumentException>(() => Planner.Plan(request));
    }

    [Fact]
    public void RejectsMissingIdentitiesAndConflictingInputs()
    {
        var sample = Sample();
        var noOwner = sample with { OwnerId = Guid.Empty };
        var noDevice = Laptop with { DeviceId = Guid.Empty };
        var missingDevice = sample with { Devices = [noDevice] };
        var noServer = Home with { ServerId = Guid.Empty };
        var missingServer = sample with { Excluded = [noServer] };
        var denied = Laptop with { Allowed = false };
        var ambiguousDevice = sample with { Devices = [Laptop, denied] };
        var negative = new InterfaceSelection(Home, -1);
        var invalidPriority = sample with { Included = [negative] };
        var neutral = new InterfaceSelection(Home);
        var conflict = sample with { Template = [Primary, neutral] };
        var assigned = new CurrentAssignment(Laptop.DeviceId, Home);
        var revoked = assigned with { Allowed = false };
        var ambiguousAssignment = sample with { Current = [assigned, revoked] };
        Assert.Throws<ArgumentException>(() => Planner.Plan(noOwner));
        Assert.Throws<ArgumentException>(() => Planner.Plan(missingDevice));
        Assert.Throws<ArgumentException>(() => Planner.Plan(missingServer));
        Assert.Throws<ArgumentException>(() => Planner.Plan(ambiguousDevice));
        Assert.Throws<ArgumentException>(() => Planner.Plan(invalidPriority));
        Assert.Throws<ArgumentException>(() => Planner.Plan(conflict));
        Assert.Throws<ArgumentException>(() => Planner.Plan(ambiguousAssignment));
    }

    private static CompositionRequest Sample()
    {
        var devices = new[] { Laptop };
        var template = new[] { Primary, Reserve };
        var included = Array.Empty<InterfaceSelection>();
        var excluded = Array.Empty<AccessInterface>();
        var current = Array.Empty<CurrentAssignment>();
        var offline = new HashSet<Guid>();
        return new CompositionRequest(Owner, true, devices, template, included, excluded, current, offline);
    }
}
