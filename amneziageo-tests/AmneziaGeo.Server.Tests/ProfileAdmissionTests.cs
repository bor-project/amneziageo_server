using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

#pragma warning disable xUnit1030

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task ProfileAdmissionDistinguishesActivationFromReadAndUnbindsOnlyOneProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        var id = pair.Peer.Id.ToString(CultureInfo.InvariantCulture);
        var xray = pair.Configuration.ToString("D");
        var open = await admission.AdmitAsync("awg", id, null, false, true, ct).ConfigureAwait(false);
        Assert.False(open.Restricted);
        var rules = await bench.Db.ProfileAdmissions.CountAsync(ct).ConfigureAwait(false);
        Assert.Equal(0, rules);
        var basic = await admission.SettingsAsync("template", "default", ct).ConfigureAwait(false);
        var flags = new ProfileAccessDraft(basic.Stamp, true, true);
        await admission.SaveAsync("template", "default", flags, false, ct).ConfigureAwait(false);
        var foreign = await admission.AdmitAsync("awg", id, "phone", false, true, ct).ConfigureAwait(false);
        Assert.Equal("amneziageo-required", foreign.Error);
        var missing = await admission.AdmitAsync("awg", id, null, true, true, ct).ConfigureAwait(false);
        Assert.Equal("device-id-required", missing.Error);
        var preview = await admission.AdmitAsync("awg", id, "phone", true, false, ct).ConfigureAwait(false);
        Assert.Null(preview.Secret);
        Assert.False(preview.Bound);
        var initial = await admission.SettingsAsync("awg", id, ct).ConfigureAwait(false);
        var first = await admission.AdmitAsync("awg", id, "pc", true, true, ct).ConfigureAwait(false);
        Assert.True(first.Bound);
        Assert.NotNull(first.Secret);
        var same = await admission.AdmitAsync("awg", id, "pc", true, true, ct).ConfigureAwait(false);
        Assert.Equal(first.Secret, same.Secret);
        var wrong = await admission.AdmitAsync("awg", id, "phone", true, true, ct).ConfigureAwait(false);
        Assert.Equal("device-mismatch", wrong.Error);
        Assert.Null(wrong.Secret);
        var stale = new ProfileAccessDraft(initial.Stamp, null, null);
        await Assert.ThrowsAsync<PanelFault>(() => admission.SaveAsync("awg", id, stale, true, ct)).ConfigureAwait(false);
        var inherited = await admission.SettingsAsync("xray", xray, ct).ConfigureAwait(false);
        Assert.True(inherited.TemplateAmneziaGeoOnly);
        var custom = new ProfileAccessDraft(inherited.Stamp, null, false);
        await admission.SaveAsync("xray", xray, custom, false, ct).ConfigureAwait(false);
        var happ = await admission.AdmitAsync("xray", xray, "happ", false, true, ct).ConfigureAwait(false);
        Assert.True(happ.Bound);
        var peers = await admission.ReadAllAsync("awg", ct).ConfigureAwait(false);
        Assert.Equal(first.Secret, peers[id].Secret);
        var bindings = await admission.ReadAllAsync("xray", ct).ConfigureAwait(false);
        Assert.Equal(happ.Secret, bindings[xray].Secret);
        var bound = await admission.SettingsAsync("awg", id, ct).ConfigureAwait(false);
        var unlink = new ProfileAccessDraft(bound.Stamp, null, null);
        var free = await admission.SaveAsync("awg", id, unlink, true, ct).ConfigureAwait(false);
        Assert.False(free.Bound);
        var inactive = await admission.ReadAsync("awg", id, ct).ConfigureAwait(false);
        Assert.True(inactive.Restricted);
        Assert.Null(inactive.Secret);
        var second = await admission.AdmitAsync("awg", id, "phone", true, true, ct).ConfigureAwait(false);
        Assert.NotEqual(first.Secret, second.Secret);
        var other = await admission.ReadAsync("xray", xray, ct).ConfigureAwait(false);
        Assert.Equal(happ.Secret, other.Secret);
        var saved = await bench.Db.ProfileAdmissions.AsNoTracking().SingleAsync(p => p.ClientId == pair.Peer.Id, ct)
            .ConfigureAwait(false);
        Assert.NotEqual("phone", saved.DeviceHash);
        Assert.NotEqual(second.Secret, saved.ProtectedSecret);
        var json = JsonSerializer.Serialize(second);
        Assert.DoesNotContain("Secret", json);
        var off = await admission.SettingsAsync("template", "default", ct).ConfigureAwait(false);
        var reset = new ProfileAccessDraft(off.Stamp, false, false);
        var cleared = await admission.SaveAsync("template", "default", reset, false, ct).ConfigureAwait(false);
        var again = flags with { Stamp = cleared.Stamp };
        await admission.SaveAsync("template", "default", again, false, ct).ConfigureAwait(false);
        var empty = await admission.ReadAsync("awg", id, ct).ConfigureAwait(false);
        Assert.False(empty.Bound);
        Assert.Null(empty.Secret);
    }

    [Fact]
    public async Task ProfileAdmissionRequiresClientPermissionAndHandlesSimultaneousRegistrations()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var id = pair.Peer.Id.ToString(CultureInfo.InvariantCulture);
        var app = PanelApplication(bench);
        await using var disposable = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        using var api = PanelClient(bench, app, Scopes.ReadState, Scopes.ManageClients);
        using var reader = PanelClient(bench, app, Scopes.ReadState);
        var path = "/api/personal/profile-access/awg/" + id;
        using var denied = await reader.GetAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var initial = await api.GetFromJsonAsync<ProfileAccessState>(path, ct).ConfigureAwait(false);
        Assert.NotNull(initial);
        var update = new ProfileAccessDraft(initial.Stamp, true, null);
        using var saved = await api.PutAsJsonAsync(path, update, ct).ConfigureAwait(false);
        saved.EnsureSuccessStatusCode();
        var waiting = await saved.Content.ReadFromJsonAsync<ProfileAccessState>(ct).ConfigureAwait(false);
        Assert.NotNull(waiting);
        var pending = "/api/personal/profile-access/awg/" + id + "?after=" + Uri.EscapeDataString(waiting.Stamp);
        var watch = api.GetFromJsonAsync<ProfileAccessState>(pending, ct);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = ConnectAsync("device-a");
        var second = ConnectAsync("device-b");
        ready.SetResult();
        var both = await Task.WhenAll(first, second).ConfigureAwait(false);
        var deadline = TimeSpan.FromSeconds(5);
        var notice = await watch.WaitAsync(deadline, ct).ConfigureAwait(false);
        Assert.NotNull(notice);
        Assert.True(notice.Bound);
        Assert.Single(both, item => item.Secret != null);
        Assert.Single(both, item => item.Error == "device-mismatch");
        var panel = await api.GetStringAsync(path, ct).ConfigureAwait(false);
        Assert.DoesNotContain("device-", panel);
        Assert.DoesNotContain("secret", panel, StringComparison.OrdinalIgnoreCase);
        var current = await api.GetFromJsonAsync<ProfileAccessState>(path, ct).ConfigureAwait(false);
        Assert.NotNull(current);
        Assert.True(current.Bound);
        var unlink = update with { Stamp = current.Stamp };
        var route = path + "/unbind";
        using var response = await api.PostAsJsonAsync(route, unlink, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        async Task<AdmissionResult> ConnectAsync(string hwid)
        {
            using var scope = app.Services.CreateScope();
            var admission = scope.ServiceProvider.GetRequiredService<ProfileAdmission>();
            await ready.Task.ConfigureAwait(false);
            return await admission.AdmitAsync("awg", id, hwid, true, true, ct).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task ProfileAdmissionInvalidatesSessionsWhenMovingClientsAndResettingTheDefault()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var id = pair.Peer.Id.ToString(CultureInfo.InvariantCulture);
        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        var initial = await admission.SettingsAsync("template", "default", ct).ConfigureAwait(false);
        var locked = new ProfileAccessDraft(initial.Stamp, true, false);
        await admission.SaveAsync("template", "default", locked, false, ct).ConfigureAwait(false);
        var first = await admission.AdmitAsync("awg", id, "phone", false, true, ct).ConfigureAwait(false);
        Assert.NotNull(first.Secret);
        var draft = new ClientTemplate { Name = "mobile" };
        var members = new[] { pair.Peer.Id };
        var custom = await bench.Templates.AddAsync(draft, members, ct).ConfigureAwait(false);
        Assert.True(custom.IsOk);
        var opened = await admission.ReadAsync("awg", id, ct).ConfigureAwait(false);
        Assert.False(opened.Restricted);
        var release = await bench.Templates.FreeAsync(members, ct).ConfigureAwait(false);
        Assert.Null(release);
        var returned = await admission.ReadAsync("awg", id, ct).ConfigureAwait(false);
        Assert.True(returned.BindDevice);
        Assert.False(returned.Bound);
        Assert.Null(returned.Secret);
        var second = await admission.AdmitAsync("awg", id, "pc", true, true, ct).ConfigureAwait(false);
        Assert.NotNull(second.Secret);
        Assert.NotEqual(first.Secret, second.Secret);
        await bench.Templates.ResetDefaultAsync(ct).ConfigureAwait(false);
        await admission.SaveAsync("template", "default", locked, false, ct).ConfigureAwait(false);
        var reset = await admission.ReadAsync("awg", id, ct).ConfigureAwait(false);
        Assert.False(reset.Bound);
        Assert.Null(reset.Secret);
    }

    [Fact]
    public async Task ProfileAdmissionDoesNotEnableProtectionOnAnUnmanagedServer()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        await ConfigureAsync(publisher, ct).ConfigureAwait(false);
        await ConfigureAsync(provider, ct).ConfigureAwait(false);
        await link.ConnectAsync(publisher, provider, ct).ConfigureAwait(false);
        await GrantInterfacesAsync(provider, link.PublisherId, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<AmneziaGeo.Server.Api.Federation.PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var state = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var template = Assert.Single(state.Templates, item => item.Id is null);
        var remote = state.Interfaces.First(item => item.ServerId == link.ProviderId && item.Available);
        var target = new PanelSelection(remote.ServerId, remote.Protocol, remote.InterfaceId, 2);
        var selection = template.Selection.Append(target).ToArray();
        var draft = new PanelDraft("template", template.Stamp, Selection: selection);
        var editor = publisher.Services.GetRequiredService<PersonalPanelEditor>();
        var review = await editor.PreviewAsync(draft, ct).ConfigureAwait(false);
        var confirmed = draft with { Confirmation = review.Confirmation };
        var access = publisher.Services.GetRequiredService<ProfileAdmission>();
        var before = await access.SettingsAsync("template", "default", ct).ConfigureAwait(false);
        var protect = new ProfileAccessDraft(before.Stamp, true, false);
        var active = await access.SaveAsync("template", "default", protect, false, ct).ConfigureAwait(false);
        var refused = await Assert.ThrowsAsync<PanelFault>(() => editor.PreviewAsync(draft, ct)).ConfigureAwait(false);
        Assert.Equal("profile-access-remote", refused.Code);
        await Assert.ThrowsAsync<PanelFault>(() => editor.ApplyAsync(confirmed, ct)).ConfigureAwait(false);
        var remove = new ProfileAccessDraft(active.Stamp, false, false);
        var previous = await access.SaveAsync("template", "default", remove, false, ct).ConfigureAwait(false);
        await editor.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        var retry = protect with { Stamp = previous.Stamp };
        var blocked = await Assert.ThrowsAsync<PanelFault>(() =>
            access.SaveAsync("template", "default", retry, false, ct)).ConfigureAwait(false);
        Assert.Equal("profile-access-remote", blocked.Code);
    }

    [Fact]
    public async Task ProfileAdmissionWaitsForLinkedServerRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<AmneziaGeo.Server.Api.Federation.PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var draft = new ClientTemplate { Name = "only-local" };
        var custom = await publisher.Templates.AddAsync(draft, ct).ConfigureAwait(false);
        Assert.NotNull(custom.Record);
        var templateId = custom.Record.Id.ToString(CultureInfo.InvariantCulture);
        using var scope = publisher.Scopes.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<ProfileAdmission>();
        var initial = await access.SettingsAsync("template", templateId, ct).ConfigureAwait(false);
        var protect = new ProfileAccessDraft(initial.Stamp, true, false);
        await access.SaveAsync("template", templateId, protect, false, ct).ConfigureAwait(false);
        var state = await DelegationPanelAsync(publisher, ct).ConfigureAwait(false);
        var owner = Assert.Single(state.Owners, row => row.Id == setup.Owner);
        var move = new PanelDraft("owner", owner.Stamp, custom.Record.Id, OwnerId: owner.Id,
            Name: owner.Name, DeviceLimit: owner.DeviceLimit, Enabled: owner.Enabled,
            Published: owner.Published, Included: [], Excluded: []);
        var editor = scope.ServiceProvider.GetRequiredService<PersonalPanelEditor>();
        var refused = await Assert.ThrowsAsync<PanelFault>(() => editor.PreviewAsync(move, ct)).ConfigureAwait(false);
        Assert.Equal("profile-access-release", refused.Code);

        link.Disconnected = true;
        var template = Assert.Single(state.Templates, item => item.Id is null);
        var local = template.Selection.Where(row => row.ServerId == link.PublisherId).ToArray();
        var remove = new PanelDraft("template", template.Stamp, Selection: local);
        var review = await editor.PreviewAsync(remove, ct).ConfigureAwait(false);
        var confirmed = remove with { Confirmation = review.Confirmation };
        await editor.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        var current = await access.SettingsAsync("template", "default", ct).ConfigureAwait(false);
        var change = protect with { Stamp = current.Stamp };
        var pending = await Assert.ThrowsAsync<PanelFault>(() =>
            access.SaveAsync("template", "default", change, false, ct)).ConfigureAwait(false);
        Assert.Equal("profile-access-release", pending.Code);
        link.Disconnected = false;
        await worker.RunAsync(ct).ConfigureAwait(false);
        var saved = await access.SaveAsync("template", "default", change, false, ct).ConfigureAwait(false);
        Assert.True(saved.BindDevice);
    }

    [Fact]
    public async Task ProfileAdmissionDoesNotLoseInheritedProtectionOnAdoption()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var draft = new ClientTemplate { Name = "restricted" };
        var members = new[] { pair.Peer.Id };
        var created = await bench.Templates.AddAsync(draft, members, ct).ConfigureAwait(false);
        Assert.NotNull(created.Record);
        var templateId = created.Record.Id.ToString(CultureInfo.InvariantCulture);
        var row = await admission.SettingsAsync("template", templateId, ct).ConfigureAwait(false);
        var original = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        var stale = pair.Draft with { Confirmation = original.Confirmation };
        var lockTemplate = new ProfileAccessDraft(row.Stamp, true, true);
        await admission.SaveAsync("template", templateId, lockTemplate, false, ct).ConfigureAwait(false);
        await Assert.ThrowsAsync<PanelFault>(() => service.ApplyAsync(stale, ct)).ConfigureAwait(false);
        var preview = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        var updated = pair.Draft with { Confirmation = preview.Confirmation };
        await service.ApplyAsync(updated, ct).ConfigureAwait(false);
        var peer = pair.Peer.Id.ToString(CultureInfo.InvariantCulture);
        var effective = await admission.ReadAsync("awg", peer, ct).ConfigureAwait(false);
        Assert.True(effective.AmneziaGeoOnly);
        Assert.True(effective.BindDevice);
        Assert.False(effective.Bound);
    }

    [Fact]
    public async Task ProfileAdmissionPreservesManualAssignmentsAndAmneziaGeoOnlyDoesNotPinDevices()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench(configure: FeedServices);
        var pair = await IndependentPairAsync(bench, ct).ConfigureAwait(false);
        var admission = bench.Services.GetRequiredService<ProfileAdmission>();
        foreach (var item in pair.Draft.Profiles)
        {
            var initial = await admission.SettingsAsync(item.Protocol, item.Id, ct).ConfigureAwait(false);
            var custom = new ProfileAccessDraft(initial.Stamp, false, true);
            await admission.SaveAsync(item.Protocol, item.Id, custom, false, ct).ConfigureAwait(false);
            var fromApp = await admission.AdmitAsync(item.Protocol, item.Id, null, true, true, ct).ConfigureAwait(false);
            Assert.NotNull(fromApp.Secret);
            Assert.False(fromApp.Bound);
        }

        var service = bench.Services.GetRequiredService<PersonalAdoption>();
        var preview = await service.PreviewAsync(pair.Draft, ct).ConfigureAwait(false);
        var confirmed = pair.Draft with { Confirmation = preview.Confirmation };
        await service.ApplyAsync(confirmed, ct).ConfigureAwait(false);
        var all = await bench.Db.PersonalProfiles.AsNoTracking().Where(p => p.Adopted).ToArrayAsync(ct)
            .ConfigureAwait(false);
        Assert.Equal(2, all.Length);
        foreach (var member in all)
        {
            var profileId = member.Id.ToString("D");
            var personal = await admission.ReadAsync("personal", profileId, ct).ConfigureAwait(false);
            Assert.True(personal.AmneziaGeoOnly);
            Assert.NotNull(personal.Secret);
            var original = Assert.Single(pair.Draft.Profiles, item => item.Id == member.BindingId);
            var policies = await admission.ReadAllAsync(original.Protocol, ct).ConfigureAwait(false);
            Assert.Equal(personal.Secret, policies[original.Id].Secret);
            var effective = await admission.ReadAsync(original.Protocol, original.Id, ct).ConfigureAwait(false);
            Assert.Equal(personal.Secret, effective.Secret);
        }
    }
}
