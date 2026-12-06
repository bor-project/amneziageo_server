using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Api.Federation;

internal static class StandaloneFederationCommands
{
    internal static async Task<int> RunAsync(WebApplication app, string[] args, CancellationToken ct)
    {
        try
        {
            await app.PrepareStandaloneFederationAsync(ct).ConfigureAwait(false);
            var scope = app.Services.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                return await RunAsync(scope.ServiceProvider, args, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or JsonException)
        {
            app.Logger.LogWarning(ex, "Could not read or update federation state");
            return 1;
        }
    }

    private static async Task<int> RunAsync(IServiceProvider services, string[] args, CancellationToken ct)
    {
        var pairing = services.GetRequiredService<FederationPairing>();
        var store = services.GetRequiredService<FederationStore>();
        var options = services.GetRequiredService<StandaloneFederationOptions>();
        switch (args)
        {
            case ["federation", "invite", var address, var direction]:
                var invitation = await pairing.InviteAsync(new FederationInvitationRequest(
                    address, [new FederationRole(options.Role, direction)]), ct).ConfigureAwait(false);
                return Show(invitation, data => Console.WriteLine(data.Invitation));
            case ["federation", "inspect", var file]:
                return Show(await pairing.InspectAsync(new FederationInspectRequest(await ReadFileAsync(file, ct).ConfigureAwait(false)),
                    ct).ConfigureAwait(false), Print);
            case ["federation", "pair", var address, var direction, var file]:
                var paired = await pairing.PairAsync(new FederationPairRequest(await ReadFileAsync(file, ct).ConfigureAwait(false),
                    address, [new FederationRole(options.Role, direction)]), ct, requireSigning: true).ConfigureAwait(false);
                return Show(paired, Print);
            case ["federation", "list"]:
                var sync = services.GetRequiredService<FederationSync>();
                var peers = await store.ListExchangeAsync(ct).ConfigureAwait(false);
                Print(Compare(services, [.. peers.Select(sync.Answer)], ct));
                return 0;
            case ["federation", "remove", var id] when Guid.TryParse(id, out var peerId):
                return await store.RevokePeerAsync(peerId, ct).ConfigureAwait(false) ? 0 : Refuse("The linked server was not found.");
            case ["federation", "refresh", var id] when Guid.TryParse(id, out var peerId):
                return await RefreshAsync(services, peerId, ct).ConfigureAwait(false);
            case ["federation", "grant", var id, var file] when options.Role != "updates" && Guid.TryParse(id, out var peerId):
                return await GrantAsync(services, options, peerId, file, ct).ConfigureAwait(false);
            case ["federation", "revoke", var id, var file] when options.Role != "updates" && Guid.TryParse(id, out var peerId):
                return await RevokeAsync(services, peerId, file, ct).ConfigureAwait(false);
            default:
                var usage = """
                    federation invite <https-address> <send|receive|both>
                    federation inspect <invitation-file>
                    federation pair <https-address> <send|receive|both> <invitation-file>
                    federation list | refresh <peer-id> | remove <peer-id>
                    """;
                return Refuse(options.Role == "updates" ? usage
                    : usage + "\nfederation grant <peer-id> <publication-id-file> | revoke <peer-id> <publication-id-file>");
        }
    }

    private static async Task<int> RefreshAsync(IServiceProvider services, Guid peerId, CancellationToken ct)
    {
        var store = services.GetRequiredService<FederationStore>();
        if (await store.FindExchangeAsync(peerId, ct).ConfigureAwait(false) is not { Credentials: not null } state)
        {
            return Refuse("The signed link was not found.");
        }

        var sync = services.GetRequiredService<FederationSync>();
        var refreshed = await sync.RefreshAsync(state, ct).ConfigureAwait(false);
        if (refreshed is null)
        {
            return Refuse("The signed link was not found.");
        }

        Print(Compare(services, [sync.Answer(refreshed)], ct)[0]);
        return refreshed.Error is null ? 0 : 1;
    }

    private static FederationPeerAnswer[] Compare(IServiceProvider services, FederationPeerAnswer[] peers, CancellationToken ct) =>
        services.GetService<StandaloneUpdateCatalog>() is { } updates ? updates.Compare(peers, ct) : peers;

    private static async Task<int> GrantAsync(IServiceProvider services, StandaloneFederationOptions options, Guid peerId,
        string file, CancellationToken ct)
    {
        var store = services.GetRequiredService<FederationStore>();
        if (!options.IsEnabled
            || await store.FindExchangeAsync(peerId, ct).ConfigureAwait(false) is not { Credentials: { } link } state
            || !StandaloneFederationSource.CanSend(state, options.Role)
            || FederationProtocol.Address(state.Peer.HttpsAddress) is not { } address)
        {
            return Refuse("The signed link does not allow sending publications.");
        }

        var id = await ReadFileAsync(file, ct).ConfigureAwait(false);
        var publications = services.GetRequiredService<SubscriptionPublications>();
        if (!ClientRules.IsSubscription(id)
            || await publications.ReadPublicationAsync(id, ct).ConfigureAwait(false) is not { IsEnabled: true, Configs.Count: > 0 } publication)
        {
            return Refuse("The enabled local publication was not found.");
        }

        var document = StandaloneFederationSource.Document(string.Empty, publication, 2, options.Role);
        if (FederationReplicaFormat.Links(document.Body, document.MemberIds) is null)
        {
            return Refuse("The publication contains an invalid or oversized configuration.");
        }

        var grants = services.GetRequiredService<StandaloneFederationGrants>();
        var token = await grants.MintAsync(peerId, link.LinkId, id, ct).ConfigureAwait(false);
        if (token is null)
        {
            return Refuse("The grant already exists or could not be added.");
        }

        if (options.Role == "subscriptions")
        {
            Console.WriteLine(new Uri(address, $"api/federation/subscriptions/{token}").AbsoluteUri);
        }
        else
        {
            foreach (var member in publication.Configs)
            {
                var memberId = member.MemberId.ToString(CultureInfo.InvariantCulture);
                Console.WriteLine(new Uri(address, $"api/federation/configs/{token}/{memberId}").AbsoluteUri);
            }
        }

        return 0;
    }

    private static async Task<int> RevokeAsync(IServiceProvider services, Guid peerId, string file, CancellationToken ct)
    {
        var store = services.GetRequiredService<FederationStore>();
        if (await store.FindExchangeAsync(peerId, ct).ConfigureAwait(false) is not { Credentials: { } link })
        {
            return Refuse("The signed link was not found.");
        }

        var id = await ReadFileAsync(file, ct).ConfigureAwait(false);
        var grants = services.GetRequiredService<StandaloneFederationGrants>();
        return ClientRules.IsSubscription(id) && await grants.RevokeAsync(peerId, link.LinkId, id, ct).ConfigureAwait(false)
            ? 0
            : Refuse("The publication grant was not found.");
    }

    private static async Task<string> ReadFileAsync(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 4096)
        {
            return string.Empty;
        }

        using var text = new StreamReader(file);
        return (await text.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
    }

    private static int Show<T>(FederationAction<T> result, Action<T> success) where T : class
    {
        if (result.Data is null)
        {
            return Refuse(result.Fault?.Message ?? "The federation operation could not be completed.");
        }

        success(result.Data);
        return 0;
    }

    private static void Print<T>(T data) => Console.WriteLine(JsonSerializer.Serialize(data, FederationProtocol.Json));

    private static int Refuse(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
