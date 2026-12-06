using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Updates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

[Collection(PanelCommandTests.Utility)]
public sealed class FederationPolicyCommandTests : IDisposable
{
    private const string Address = "https://peer.example.net/";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("amneziageo-standalone-policy-");

    [Fact]
    public async Task UpdatesCommandsPersistRefreshAndDirectionSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder([]);
        await builder.AddStandaloneUpdateFederationAsync(new ReleaseStore(_folder.FullName), ct).ConfigureAwait(false);
        var app = builder.Build();
        await using (app.ConfigureAwait(false))
        {
            var peer = Guid.NewGuid();
            var link = new FederationCredentials("test-link", [1]);
            await AddPeerAsync(app, peer, "updates", "send", link, ct).ConfigureAwait(false);
            await AssertCommandOutputAsync(app, peer, ct).ConfigureAwait(false);
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, "--manual").ConfigureAwait(false));
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, "updates", "send-catalog", "off").ConfigureAwait(false));
            Assert.Equal(2, await RunPolicyAsync(app, peer, ct, "updates", "receive-catalog", "on").ConfigureAwait(false));
            Assert.Equal(2, await RunPolicyAsync(app, peer, ct, "updates", "trusted", "on").ConfigureAwait(false));
            Assert.Equal(2, await RunPolicyAsync(app, peer, ct, "configs", "trusted", "on").ConfigureAwait(false));
            Assert.Equal(2, await RunPolicyAsync(app, peer, ct, "--manual", "--auto").ConfigureAwait(false));

            var policy = await ReadPolicyAsync(app, peer, ct).ConfigureAwait(false);
            Assert.False(policy.AutomaticRefresh);
            var role = Assert.Single(policy.Roles);
            Assert.Equal("updates", role.Role);
            Assert.False(role.SendCatalog);
            Assert.False(role.ReceiveCatalog);
            Assert.False(role.Trusted);
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, "--auto").ConfigureAwait(false));
            Assert.True((await ReadPolicyAsync(app, peer, ct).ConfigureAwait(false)).AutomaticRefresh);
        }
    }

    [Theory]
    [InlineData("configs")]
    [InlineData("subscriptions")]
    public async Task PublicationCommandsEnforceTrustAndSeparateReceivingFromServing(string role)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateSlimBuilder([]);
        var publications = role == "configs"
            ? SubscriptionPublications.ForConfigs(_folder.FullName)
            : new SubscriptionPublications(_folder.FullName);
        builder.AddStandaloneFederation(_folder.FullName, role, new SubscriptionSettings(), publications);
        var app = builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.PrepareStandaloneFederationAsync(ct).ConfigureAwait(false);
            var peer = Guid.NewGuid();
            var link = new FederationCredentials("test-link", [1]);
            const string publication = "publication";
            await AddPeerAsync(app, peer, role, "both", link, ct).ConfigureAwait(false);

            var grants = app.Services.GetRequiredService<StandaloneFederationGrants>();
            Assert.Null(await grants.MintAsync(peer, link.LinkId, publication, ct).ConfigureAwait(false));
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, role, "trusted", "on").ConfigureAwait(false));
            var token = await grants.MintAsync(peer, link.LinkId, publication, ct).ConfigureAwait(false);
            Assert.NotNull(token);
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, role, "trusted", "off").ConfigureAwait(false));
            Assert.Empty(await grants.ReadAsync(peer, link.LinkId, ct).ConfigureAwait(false));
            Assert.Null(await grants.MintAsync(peer, link.LinkId, publication, ct).ConfigureAwait(false));
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, role, "trusted", "on").ConfigureAwait(false));
            Assert.Empty(await grants.ReadAsync(peer, link.LinkId, ct).ConfigureAwait(false));
            var newToken = await grants.MintAsync(peer, link.LinkId, publication, ct).ConfigureAwait(false);
            Assert.NotNull(newToken);
            Assert.NotEqual(token, newToken);

            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, role, "receive-replicas", "off").ConfigureAwait(false));
            var settings = Assert.Single((await ReadPolicyAsync(app, peer, ct).ConfigureAwait(false)).Roles);
            Assert.False(settings.ReceiveReplicas);
            Assert.False(settings.ServeReplicas);
            Assert.Equal(2, await RunPolicyAsync(app, peer, ct, role, "serve-replicas", "on").ConfigureAwait(false));
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, role, "receive-replicas", "on").ConfigureAwait(false));
            Assert.False(Assert.Single((await ReadPolicyAsync(app, peer, ct).ConfigureAwait(false)).Roles).ServeReplicas);
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct, role, "serve-replicas", "on").ConfigureAwait(false));
            Assert.True(Assert.Single((await ReadPolicyAsync(app, peer, ct).ConfigureAwait(false)).Roles).ServeReplicas);
        }
    }

    private static async Task AssertCommandOutputAsync(WebApplication app, Guid peer, CancellationToken ct)
    {
        var before = Console.Out;
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        Console.SetOut(output);
        try
        {
            Assert.Equal(0, await RunPolicyAsync(app, peer, ct).ConfigureAwait(false));
        }
        finally
        {
            Console.SetOut(before);
        }

        using var document = JsonDocument.Parse(output.ToString());
        var data = document.RootElement;
        Assert.Equal(peer, data.GetProperty("serverId").GetGuid());
        Assert.True(data.GetProperty("exchange").GetProperty("enabled").GetBoolean());
        Assert.True(data.GetProperty("policy").GetProperty("automaticRefresh").GetBoolean());
        Assert.False(data.TryGetProperty("peerKey", out _));
        Assert.False(data.TryGetProperty("linkId", out _));
    }

    private static Task<int> RunPolicyAsync(WebApplication app, Guid peer, CancellationToken ct, params string[] changes) =>
        StandaloneFederationCommands.RunAsync(app, ["federation", "policy", peer.ToString(), .. changes], ct);

    private static async Task AddPeerAsync(WebApplication app, Guid peer, string role, string direction,
        FederationCredentials link, CancellationToken ct)
    {
        var scope = app.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<FederationStore>();
            var roles = JsonSerializer.Serialize(new[] { new FederationRole(role, direction) }, FederationProtocol.Json);
            Assert.True(await store.AddPeerAsync(peer, Address, roles, DateTimeOffset.UtcNow, ct, link).ConfigureAwait(false));
        }
    }

    private static async Task<FederationPeerPolicy> ReadPolicyAsync(WebApplication app, Guid peer, CancellationToken ct)
    {
        var scope = app.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            var store = scope.ServiceProvider.GetRequiredService<FederationStore>();
            var state = await store.FindExchangeAsync(peer, ct).ConfigureAwait(false);
            Assert.NotNull(state);
            return state.Policy;
        }
    }

    public void Dispose()
    {
        var options = new StandaloneFederationOptions("updates", true, Path.Combine(_folder.FullName, "federation", "exchange.db"));
        using var connection = new SqliteConnection(options.ConnectionString);
        SqliteConnection.ClearPool(connection);
        _folder.Delete(recursive: true);
    }
}
