using System.Security.Cryptography;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed class PersonalOwnerRegistryTests
{
    [Fact]
    public async Task RegistrationKeepsOneProtectedSubscriptionAcrossScopesAndRetries()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        var registry = new PersonalOwnerRegistry(bench.Db, protection);
        var id = Guid.NewGuid();
        var template = new ClientTemplate { Name = "home" };
        var created = await bench.Templates.AddAsync(template, ct).ConfigureAwait(false);
        Assert.True(created.IsOk, created.Message);
        var draft = new PersonalOwnerDraft(id, "  office  ", created.Record!.Id, 2, true);
        var registered = await registry.RegisterAsync(draft, ct).ConfigureAwait(false);
        var original = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(id, registered.Id);
        Assert.Equal("office", registered.Name);
        Assert.Equal(draft.TemplateId, registered.TemplateId);
        Assert.Equal(draft.DeviceLimit, registered.DeviceLimit);
        Assert.True(registered.Enabled);
        Assert.True(registered.Published);
        Assert.Equal(original.Id, registered.SubscriptionId);
        Assert.NotEqual(id, registered.SubscriptionId);

        using var scope = bench.Scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var reopened = new PersonalOwnerRegistry(db, protection);
        var loaded = await reopened.FindAsync(id, ct).ConfigureAwait(false);
        Assert.Equal(registered, loaded);
        var trimmed = draft with { Name = registered.Name };
        var repeated = await reopened.RegisterAsync(trimmed, ct).ConfigureAwait(false);
        Assert.Equal(registered, repeated);
        var owner = await db.PersonalOwners.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(1, owner.Revision);
        var saved = await db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(original.ProtectedToken, saved.ProtectedToken);
        Assert.Equal(original.TokenHash, saved.TokenHash);

        var parent = protection.CreateProtector("AmneziaGeo.PersonalSubscription.v1");
        var purpose = saved.Id.ToString("D");
        var protector = parent.CreateProtector(purpose);
        var token = protector.Unprotect(saved.ProtectedToken);
        var hash = RefreshTokenStore.Fingerprint(token);
        var lookup = Convert.ToHexStringLower(hash);
        Assert.Equal(64, token.Length);
        Assert.Equal(lookup, saved.TokenHash);
        var otherPurpose = id.ToString("D");
        var other = parent.CreateProtector(otherPurpose);
        Assert.Throws<CryptographicException>(() => other.Unprotect(saved.ProtectedToken));
        var panel = PanelDefaults.Settings with { SubscriptionNameTemplate = "{HOST}-{CLIENT}-{ID}" };
        var title = repeated.Title(panel, "vpn.example");
        var expected = $"vpn.example-office-{id:D}";
        Assert.Equal(expected, title);
    }

    [Fact]
    public async Task ConflictingRequestsLeaveTheOriginalRegistrationIntact()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        var registry = new PersonalOwnerRegistry(bench.Db, protection);
        var id = Guid.NewGuid();
        var draft = new PersonalOwnerDraft(id, "home", null, 2, true);
        var registered = await registry.RegisterAsync(draft, ct).ConfigureAwait(false);
        var changes = new[]
        {
            draft with { Name = "office" },
            draft with { TemplateId = 1 },
            draft with { DeviceLimit = 3 },
            draft with { Published = false },
        };
        foreach (var change in changes)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => registry.RegisterAsync(change, ct))
                .ConfigureAwait(false);
        }

        var final = await registry.FindAsync(id, ct).ConfigureAwait(false);
        Assert.Equal(registered, final);
        var subscription = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        Assert.Equal(registered.SubscriptionId, subscription.Id);
    }

    [Fact]
    public async Task MissingTemplateLeavesNoOwnerOrSubscriptionAndAllowsCorrectedRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        var registry = new PersonalOwnerRegistry(bench.Db, protection);
        var id = Guid.NewGuid();
        var draft = new PersonalOwnerDraft(id, "home", 999, 0, false);
        await Assert.ThrowsAsync<ArgumentException>(() => registry.RegisterAsync(draft, ct)).ConfigureAwait(false);
        var owners = await bench.Db.PersonalOwners.AnyAsync(ct).ConfigureAwait(false);
        var subscriptions = await bench.Db.PersonalSubscriptions.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(owners);
        Assert.False(subscriptions);
        var corrected = draft with { TemplateId = null };
        var owner = await registry.RegisterAsync(corrected, ct).ConfigureAwait(false);
        Assert.Equal(id, owner.Id);
        Assert.False(owner.Published);
    }

    [Fact]
    public async Task MatchingDisplayNamesDoNotMergeDifferentOwners()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var protection = new EphemeralDataProtectionProvider();
        var registry = new PersonalOwnerRegistry(bench.Db, protection);
        var id = Guid.NewGuid();
        var first = new PersonalOwnerDraft(id, "phone", null, 1, true);
        var second = first with { Id = Guid.NewGuid() };
        var left = await registry.RegisterAsync(first, ct).ConfigureAwait(false);
        var right = await registry.RegisterAsync(second, ct).ConfigureAwait(false);
        Assert.NotEqual(left.SubscriptionId, right.SubscriptionId);
        var saved = await bench.Db.PersonalSubscriptions.AsNoTracking()
            .ToDictionaryAsync(row => row.OwnerId, ct).ConfigureAwait(false);
        Assert.NotEqual(saved[left.Id].TokenHash, saved[right.Id].TokenHash);
    }
}
