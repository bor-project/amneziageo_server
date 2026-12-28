using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    [Fact]
    public async Task PersonalDelegationGrantsUseHttpsAndCheckScopesAndRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        await ConfigureAsync(provider, ct).ConfigureAwait(false);
        await link.ConnectAsync(publisher, provider, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-1);
        var end = now.AddDays(1);
        using var root = Issuing.Root("CN=Personal grant test authority", now);
        using var leaf = Issuing.Leaf(root, "*.example.test", start, end);
        var app = PanelApplication(provider, delegation: Register);
        await using var disposal = app.ConfigureAwait(false);
        await app.StartAsync(ct).ConfigureAwait(false);
        var url = app.Urls.Single();
        var authority = new Uri(url);
        var endpoint = new Uri($"https://provider.example.test:{authority.Port}");
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
        };
        policy.CustomTrustStore.Add(root);
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = ConnectFeedAsync,
            SslOptions = { CertificateChainPolicy = policy },
        };
        using var api = new HttpClient(handler, false) { BaseAddress = endpoint };
        using var transport = new HttpClient(handler, false) { BaseAddress = endpoint };
        link.Https = transport;
        var path = $"/api/federation/peers/{link.PublisherId:D}/personal";
        using var anonymous = await api.GetAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var scopes = new[] { Scopes.ManageAccess, Scopes.ManageRouting, Scopes.ManageClients };
        foreach (var missing in scopes)
        {
            var partial = scopes.Where(scope => scope != missing).ToArray();
            Authorize(partial);
            using var refused = await api.GetAsync(path, ct).ConfigureAwait(false);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }

        Authorize(scopes);
        using var current = await api.GetAsync(path, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.True(current.Headers.CacheControl?.NoStore);
        var view = await current.Content.ReadFromJsonAsync<GrantView>(ct).ConfigureAwait(false);
        Assert.NotNull(view);
        Assert.Empty(view.Selected);
        Assert.True(view.CanGrant);
        var awg = Assert.Single(view.Interfaces, item => item.Protocol == "awg");
        var selected = new PanelTarget(awg.ServerId, awg.Protocol, awg.InterfaceId);
        var invalid = selected with { ServerId = link.PublisherId };
        var wrong = new GrantEdit(view.PairedAt, view.Revision, [invalid]);
        using var bad = await api.PutAsJsonAsync(path, wrong, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var draft = new GrantEdit(view.PairedAt, view.Revision, [selected]);
        using var applied = await api.PutAsJsonAsync(path, draft, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, applied.StatusCode);
        using var stale = await api.PutAsJsonAsync(path, draft, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var exchange = publisher.Services.GetRequiredService<IPersonalExchange>();
        var discovery = new DelegationRequest("catalog");
        var catalog = await exchange.SendAsync(link.ProviderId, discovery, ct).ConfigureAwait(false);
        Assert.NotNull(catalog?.Interfaces);
        var entry = Assert.Single(catalog.Interfaces);
        Assert.Equal("awg", entry.Protocol);
        var origin = Guid.NewGuid();
        var add = new DelegationRequest("create", origin, 1, entry.Protocol, entry.InterfaceId, entry.Grant);
        var accepted = await exchange.SendAsync(link.ProviderId, add, ct).ConfigureAwait(false);
        Assert.Equal("ok", accepted?.Status);
        var read = add with { Action = "file" };
        var file = await exchange.SendAsync(link.ProviderId, read, ct).ConfigureAwait(false);
        Assert.False(string.IsNullOrEmpty(file?.Body));
        var remove = add with { Action = "revoke", Generation = 2 };
        var revoked = await exchange.SendAsync(link.ProviderId, remove, ct).ConfigureAwait(false);
        Assert.Equal("ok", revoked?.Status);
        var unavailable = await exchange.SendAsync(link.ProviderId, read, ct).ConfigureAwait(false);
        Assert.Null(unavailable);
        await app.StopAsync(ct).ConfigureAwait(false);

        void Register(WebApplicationBuilder builder)
        {
            builder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(leaf)));
            builder.Services.AddSingleton<FederationSignatures>();
            builder.Services.AddSingleton<IFederationTransport>(link);
            builder.Services.AddPersonalDelegation();
        }

        void Authorize(string[] permissions)
        {
            var allowed = permissions.ToHashSet(StringComparer.Ordinal);
            var caller = new Principal(1, "operator", AuthScheme.Password, 1, allowed);
            var token = provider.Issuer.Issue(caller, provider.Clock.Now);
            api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    [Fact]
    public async Task PersonalDelegationRemovesOnlyTheWithdrawnGrantAndRenewsAccessWithFreshCredentials()
    {
        var ct = TestContext.Current.CancellationToken;
        var link = new DelegationLink();
        using var publisher = new Bench(configure: link.Configure);
        using var provider = new Bench(configure: link.Configure);
        var setup = await PrepareDelegationAsync(publisher, provider, link, ct).ConfigureAwait(false);
        var worker = publisher.Services.GetRequiredService<PersonalDelegation>();
        await worker.RunAsync(ct).ConfigureAwait(false);
        var first = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var original = Assert.Single(first.Manifest.Items, item => item.Server == link.ProviderId && item.Protocol == "awg");
        Assert.Equal("ready", original.State);
        var access = provider.Services.GetRequiredService<InterfaceGrants>();
        var all = await access.ReadAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.NotNull(all);
        var retained = all.Selected.Where(item => item.Protocol == "xray").ToArray();
        var edit = new GrantEdit(all.PairedAt, all.Revision, retained);
        await access.SaveAsync(link.PublisherId, edit, ct).ConfigureAwait(false);
        var pending = await access.ReadAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.NotNull(pending);
        Assert.Equal(1, pending.PendingRevocations);
        var blocked = await setup.Reader.SendAsync(ct, original.Url).ConfigureAwait(false);
        Assert.NotEqual(200, blocked.Status);
        Assert.Empty(blocked.Body);
        var service = provider.Services.GetRequiredService<PersonalDelegation>();
        await service.RunAsync(ct).ConfigureAwait(false);
        var cleaned = await provider.Clients.ListAsync(ct).ConfigureAwait(false);
        Assert.Empty(cleaned);
        var current = await access.ReadAsync(link.PublisherId, ct).ConfigureAwait(false);
        Assert.NotNull(current);
        Assert.Equal(0, current.PendingRevocations);
        await worker.RunAsync(ct).ConfigureAwait(false);
        var waiting = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var removal = Assert.Single(waiting.Manifest.Revoked);
        Assert.Equal(original.Id, removal.Id);
        Assert.True(removal.Generation >= original.Generation);
        var active = waiting.Manifest.Items.Where(p => p.Id != original.Id).ToArray();
        Assert.Equal(3, active.Length);
        Assert.All(active, item => Assert.Equal("ready", item.State));
        var restore = new GrantEdit(current.PairedAt, current.Revision, all.Selected);
        await access.SaveAsync(link.PublisherId, restore, ct).ConfigureAwait(false);
        await worker.RunAsync(ct).ConfigureAwait(false);
        var renewed = await setup.Reader.IndexAsync(ct).ConfigureAwait(false);
        var updated = Assert.Single(renewed.Manifest.Items, item => item.Id == original.Id);
        Assert.Equal("ready", updated.State);
        Assert.True(updated.Generation > removal.Generation);
        Assert.NotEqual(original.Revision, updated.Revision);
        var old = await setup.Reader.SendAsync(ct, original.Url).ConfigureAwait(false);
        Assert.NotEqual(200, old.Status);
        var remote = await provider.Db.Set<DelegatedProfileEntity>().AsNoTracking()
            .Where(item => item.Protocol == AccessProtocol.Awg).ToArrayAsync(ct).ConfigureAwait(false);
        var assignment = Assert.Single(remote);
        Assert.True(assignment.Provisioned);
        Assert.Equal(updated.Generation, assignment.Generation);
    }
}
