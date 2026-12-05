using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record FederationReplicaGrantRequest(long[]? ClientIds, long[]? ExpectedClientIds, string? ExpectedLinkVersion);

internal sealed record FederationReplicaChoice(long ClientId, string Name, string InterfaceName, bool Available);

internal sealed record FederationReplicaGrantAnswer(
    long[] ClientIds, FederationReplicaChoice[] Choices, int Limit, string LinkVersion);

internal sealed record FederationReplicaLink(long ClientId, string Url);

internal sealed record FederationReplicaGrantSaved(long[] ClientIds, FederationReplicaLink[] Links);

internal static class FederationReplicaAdmin
{
    internal static void MapFederationReplicaAdmin(this IEndpointRouteBuilder routes)
    {
        var admin = routes.MapGroup("/api/federation/peers/{serverId:guid}/replication")
            .RequireScope(Scopes.ManageAccess)
            .RequireScope(Scopes.ManageRouting)
            .RequireScope(Scopes.ManageClients);
        admin.MapGet("", ReadAsync);
        admin.MapPut("", SaveAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
    }

    private static async Task<IResult> ReadAsync(
        Guid serverId, HttpContext http, FederationStore store, AppDbContext db, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (await store.FindExchangeAsync(serverId, ct).ConfigureAwait(false) is not { Credentials: { } link } state
            || !CanSend(state))
        {
            return Results.NotFound();
        }

        var grants = await store.GetReplicaGrantsAsync(serverId, link.LinkId, ct).ConfigureAwait(false);
        var ids = grants.Select(one => one.ClientId).Order().ToArray();
        var rows = await (
            from member in db.Clients.AsNoTracking()
            join endpoint in db.Configs.AsNoTracking() on member.ConfigId equals endpoint.Id
            let active = member.IsEnabled && endpoint.IsEnabled && member.PrivateKey != "" && member.SubscriptionId != ""
                && endpoint.ListenPort > 0 && endpoint.ListenPort <= 65535
            where active || ids.Contains(member.Id)
            orderby member.Name, endpoint.Name, member.Id
            select new { member.Id, member.Name, InterfaceName = endpoint.Name, endpoint.Host, endpoint.PublicKey, member.SubscriptionId, Active = active })
            .ToListAsync(ct).ConfigureAwait(false);
        var choices = rows.Select(one => new FederationReplicaChoice(one.Id, one.Name, one.InterfaceName,
                one.Active && ClientRules.IsSubscription(one.SubscriptionId) && FederationReplicaFeeds.EligibleHost(one.Host)
                && Curve25519.IsKey(one.PublicKey)))
            .Where(one => one.Available || ids.Contains(one.ClientId))
            .ToArray();

        return Results.Ok(new FederationReplicaGrantAnswer(ids, choices, FederationStore.MaxReplicaGrants, LinkVersion(link.LinkId)));
    }

    private static async Task<IResult> SaveAsync(
        Guid serverId, FederationReplicaGrantRequest request, HttpContext http, FederationStore store,
        ClientStore clients, ConfigStore configs, FederationOperations operations, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps)
        {
            return Refuse(403, "federation-replica-https", "manage replication using HTTPS");
        }

        if (request.ClientIds is not { } wanted || request.ExpectedClientIds is not { } expected
            || !Valid(wanted) || !Valid(expected))
        {
            return Refuse(400, "federation-replica-selection", "select eligible configurations within the allowed limit");
        }

        using var hold = operations.TryHold(serverId);
        if (hold is null)
        {
            return Refuse(409, "federation-busy", "another operation for this server is in progress");
        }

        if (await store.FindExchangeAsync(serverId, ct).ConfigureAwait(false) is not { Credentials: { } link } state
            || !CanSend(state) || FederationProtocol.Address(state.Peer.HttpsAddress) is not { } panel)
        {
            return Results.NotFound();
        }

        if (!string.Equals(request.ExpectedLinkVersion, LinkVersion(link.LinkId), StringComparison.Ordinal))
        {
            return Changed();
        }

        var grants = await store.GetReplicaGrantsAsync(serverId, link.LinkId, ct).ConfigureAwait(false);
        var existing = grants.Select(one => one.ClientId).Order().ToArray();
        if (!existing.SequenceEqual(expected.Order()))
        {
            return Changed();
        }

        foreach (var id in wanted.Except(existing))
        {
            if (await clients.FindAsync(id, ct).ConfigureAwait(false) is not { } member
                || await configs.FindAsync(member.ConfigId, ct).ConfigureAwait(false) is not { } endpoint
                || !FederationReplicaFeeds.Eligible(member, endpoint))
            {
                return Refuse(400, "federation-replica-selection", "select eligible configurations within the allowed limit");
            }
        }

        var created = await store.SetReplicaGrantsAsync(serverId, link.LinkId, wanted, expected, ct).ConfigureAwait(false);
        if (created is null)
        {
            return Changed();
        }

        var links = created.Select(one => new FederationReplicaLink(
            one.ClientId, new Uri(panel, $"api/federation/subscriptions/{one.Token}").AbsoluteUri)).ToArray();
        return Results.Ok(new FederationReplicaGrantSaved(wanted.Order().ToArray(), links));
    }

    private static string LinkVersion(string linkId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("ageo-replica-grant:" + linkId)));

    private static bool CanSend(FederationExchangeState state) =>
        FederationReplicaSync.Direction(state) is "send" or "both";

    private static bool Valid(long[] ids) =>
        ids.Length <= FederationStore.MaxReplicaGrants && ids.All(id => id > 0) && ids.Distinct().Count() == ids.Length;

    private static IResult Changed() =>
        Refuse(409, "federation-replica-changed", "reload the grants and try again");

    private static IResult Refuse(int status, string error, string message) =>
        Results.Json(new Failure(error, message), statusCode: status);
}
