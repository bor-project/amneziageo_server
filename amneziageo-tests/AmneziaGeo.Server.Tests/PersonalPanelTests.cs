using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalPanelRequiresClientManagementToChangeAccessOrReadTheInvitation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var owner = await CreateAsync(bench, 1, ct).ConfigureAwait(false);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var slot = await ReserveDeviceAsync(bench, owner.Id, "Phone", ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-1);
        var end = now.AddDays(1);
        using var place = new Issuing.Place();
        using var root = Issuing.Root("CN=Panel test authority", now);
        using var leaf = Issuing.Leaf(root, "sub.example.test", start, end);
        var authorities = new X509Certificate2Collection(root);
        var verdicts = new CertificateVerdicts(roots: authorities);
        var service = bench.Services.GetRequiredService<SubscriptionState>();
        service.Current = service.Current with
        {
            Separate = true,
            Port = 57432,
            Certificate = Issuing.Write(place.Root, leaf),
            CertificateKey = Path.Combine(place.Root, "privkey.pem"),
        };
        var app = PanelApplication(bench, verdicts);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var anonymous = PanelClient(bench, app);
        using var outsider = PanelClient(bench, app, Scopes.ManageAccess);
        using var reader = PanelClient(bench, app, Scopes.ReadState);
        using var writer = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);

        using var unknown = await anonymous.GetAsync(PanelPath, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        using var denied = await outsider.GetAsync(PanelPath, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var state = await StateAsync(reader, ct, owner.Token).ConfigureAwait(false);
        var row = Assert.Single(state.Owners);
        var edit = OwnerEdit(row) with { Published = false };
        var preview = await PreviewAsync(writer, edit, ct).ConfigureAwait(false);
        var approved = edit with { Confirmation = preview.Confirmation };
        var invitation = $"{PanelPath}/{owner.Id}/devices/{slot.Id}/invitation";
        var retry = $"{PanelPath}/{owner.Id}/retry";
        await CheckDeniedAsync(anonymous, HttpStatusCode.Unauthorized).ConfigureAwait(false);
        await CheckDeniedAsync(reader, HttpStatusCode.Forbidden).ConfigureAwait(false);
        await CheckDeniedAsync(outsider, HttpStatusCode.Forbidden).ConfigureAwait(false);

        using var response = await writer.PostAsync(invitation, null, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var content = await response.Content.ReadFromJsonAsync<JsonElement>(ct).ConfigureAwait(false);
        var url = content.GetProperty("url").GetString();
        Assert.NotNull(url);
        var expected = $"https://sub.example.test:57432/custom/sub/personal/{owner.SubscriptionId:D}?format=mixed#ag2.";
        var valid = url.StartsWith(expected, StringComparison.Ordinal) && url.EndsWith(slot.Token, StringComparison.Ordinal);
        Assert.True(valid);
        await ApplyAsync(writer, edit, preview, ct).ConfigureAwait(false);
        using var paused = await writer.PostAsync(invitation, null, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Conflict, paused.StatusCode);
        var inactive = await StateAsync(writer, ct, owner.Token).ConfigureAwait(false);
        var saved = Assert.Single(inactive.Owners);
        Assert.False(saved.Published);
        Assert.True(saved.Enabled);
        Assert.True(service.Current.IsEnabled);
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task CheckDeniedAsync(HttpClient client, HttpStatusCode status)
        {
            using var offered = await client.PostAsJsonAsync(PreviewPath, edit, ct).ConfigureAwait(false);
            using var applied = await client.PostAsJsonAsync(ApplyPath, approved, ct).ConfigureAwait(false);
            using var link = await client.PostAsync(invitation, null, ct).ConfigureAwait(false);
            using var repeated = await client.PostAsync(retry, null, ct).ConfigureAwait(false);
            Assert.Equal(status, offered.StatusCode);
            Assert.Equal(status, applied.StatusCode);
            Assert.Equal(status, link.StatusCode);
            Assert.Equal(status, repeated.StatusCode);
        }
    }

    [Fact]
    public async Task PersonalPanelValidatesTargetsAndCreatesOneSubscriptionOnlyAfterConfirmation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        await ConfigureAsync(bench, ct).ConfigureAwait(false);
        var app = PanelApplication(bench);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        var initial = await StateAsync(api, ct).ConfigureAwait(false);
        var template = initial.Templates.Single(item => item.Id is null);
        var awg = template.Selection.Single(item => item.Protocol == "awg");
        var xray = template.Selection.Single(item => item.Protocol == "xray");
        var unknown = awg with { ServerId = Guid.NewGuid() };
        var missing = awg with { InterfaceId = "9223372036854775807" };
        var duplicate = xray with { Priority = awg.Priority };
        var edit = new PanelDraft("template", template.Stamp);
        var forged = edit with { Selection = [unknown] };
        var nonexistent = edit with { Selection = [missing] };
        var conflicting = edit with { Selection = [awg, duplicate] };
        var invalid = new[] { forged, nonexistent, conflicting };
        foreach (var draft in invalid)
        {
            await RefusedAsync(api, PreviewPath, draft, HttpStatusCode.BadRequest, "personal-invalid", ct)
                .ConfigureAwait(false);
        }

        var create = new PanelDraft("owner", "")
        {
            OwnerId = Guid.NewGuid(),
            Name = "Office",
            DeviceLimit = 2,
            Enabled = true,
            Published = true,
            Included = [],
            Excluded = [],
        };
        var preview = await PreviewAsync(api, create, ct).ConfigureAwait(false);
        Assert.Empty(preview.Changes);
        Assert.Equal(2, preview.Effective.Count);
        var abandoned = await StateAsync(api, ct).ConfigureAwait(false);
        Assert.Empty(abandoned.Owners);
        var subscriptions = await bench.Db.PersonalSubscriptions.AnyAsync(ct).ConfigureAwait(false);
        Assert.False(subscriptions);

        var confirmed = create with { Confirmation = preview.Confirmation };
        var competing = create with { OwnerId = Guid.NewGuid(), Name = " office " };
        var competingPreview = await PreviewAsync(api, competing, ct).ConfigureAwait(false);
        var second = competing with { Confirmation = competingPreview.Confirmation };
        var altered = confirmed with { DeviceLimit = 0 };
        await RefusedAsync(api, ApplyPath, altered, HttpStatusCode.Conflict, "personal-stale", ct)
            .ConfigureAwait(false);
        var first = SubmitAsync();
        var duplicateRequest = SubmitAsync();
        var statuses = await Task.WhenAll(first, duplicateRequest).ConfigureAwait(false);
        Assert.Contains(HttpStatusCode.NoContent, statuses);
        Assert.Contains(HttpStatusCode.Conflict, statuses);
        await RefusedAsync(api, ApplyPath, confirmed, HttpStatusCode.Conflict, "personal-changed", ct)
            .ConfigureAwait(false);
        await RefusedAsync(api, ApplyPath, second, HttpStatusCode.Conflict, "personal-duplicate", ct)
            .ConfigureAwait(false);
        var issued = await bench.Db.PersonalSubscriptions.AsNoTracking().SingleAsync(ct).ConfigureAwait(false);
        var saved = await StateAsync(api, ct, issued.TokenHash, issued.ProtectedToken).ConfigureAwait(false);
        var owner = Assert.Single(saved.Owners);
        Assert.Equal(create.OwnerId, owner.Id);
        Assert.Equal(owner.Id, issued.OwnerId);
        Assert.Equal(2, owner.DeviceLimit);
        Assert.Equal(2, owner.Effective.Count);
        Assert.Empty(owner.Devices);
        await app.StopAsync(ct).ConfigureAwait(false);

        async Task<HttpStatusCode> SubmitAsync()
        {
            using var response = await api.PostAsJsonAsync(ApplyPath, confirmed, ct).ConfigureAwait(false);
            return response.StatusCode;
        }
    }

    private static PanelDraft OwnerEdit(PanelOwner owner) =>
        new("owner", owner.Stamp, owner.TemplateId)
        {
            OwnerId = owner.Id,
            Name = owner.Name,
            DeviceLimit = owner.DeviceLimit,
            Enabled = owner.Enabled,
            Published = owner.Published,
            Included = [.. owner.Included],
            Excluded = [.. owner.Excluded],
        };
}
