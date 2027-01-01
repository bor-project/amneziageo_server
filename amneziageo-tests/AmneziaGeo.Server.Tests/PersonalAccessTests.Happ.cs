using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Subscriptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task HappAuthorizationReusesItsSeatAcrossNativeEnrollmentAndRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: Services);
        var owner = await CreateAsync(bench, 2, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var seat = await ReserveDeviceAsync(bench, owner.Id, "One", ct).ConfigureAwait(false);
        using var scope = bench.Scopes.CreateScope();
        var provider = scope.ServiceProvider;
        var registry = provider.GetRequiredService<PersonalDeviceRegistry>();
        var protection = provider.GetRequiredService<IDataProtectionProvider>();
        var invitations = new PersonalHappInvitations(protection, NullLogger<PersonalHappInvitations>.Instance);
        var issued = new PersonalHappGrant(owner.SubscriptionId, seat.Id, seat.Token);
        var ticket = invitations.Issue(issued);
        Assert.DoesNotContain(seat.Token, ticket, StringComparison.Ordinal);

        var unrelated = Guid.NewGuid();
        Assert.Null(invitations.Read(ticket, unrelated));
        Assert.Null(invitations.Read(ticket[..^8], owner.SubscriptionId));
        var parsed = Assert.IsType<PersonalHappGrant>(invitations.Read(ticket, owner.SubscriptionId));
        var before = await registry.RequestHappAsync(parsed, false, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Pending, before.Status);
        var alternate = parsed with { Device = unrelated };
        var denied = await registry.RequestHappAsync(alternate, true, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Denied, denied.Status);

        var active = await registry.RequestHappAsync(parsed, true, ct).ConfigureAwait(false);
        Assert.True(active.BoundNow);
        Assert.Equal(seat.Id, active.DeviceId);
        Assert.Equal(AdmissionStatus.Allowed, active.Status);
        var installed = NewKey();
        var native = await RequestAsync(bench, seat.Token, "native-hwid", installed, ct).ConfigureAwait(false);
        Assert.Equal(seat.Id, native.DeviceId);
        Assert.Equal(AdmissionStatus.Allowed, native.Status);
        var stillHapp = await registry.RequestHappAsync(parsed, true, ct).ConfigureAwait(false);
        Assert.False(stillHapp.BoundNow);
        Assert.Equal(seat.Id, stillHapp.DeviceId);
        Assert.Equal(1, await bench.Db.PersonalDevices.CountAsync(ct).ConfigureAwait(false));

        var manager = bench.Services.GetRequiredService<PersonalAccessManager>();
        await manager.SetDeviceAsync(owner.Id, seat.Id, false, ct).ConfigureAwait(false);
        var revoked = await registry.RequestHappAsync(parsed, true, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Revoked, revoked.Status);
        await manager.SetDeviceAsync(owner.Id, seat.Id, true, ct).ConfigureAwait(false);
        var restored = await registry.RequestHappAsync(parsed, false, ct).ConfigureAwait(false);
        Assert.Equal(AdmissionStatus.Allowed, restored.Status);
        Assert.Equal(seat.Id, restored.DeviceId);
    }
}
