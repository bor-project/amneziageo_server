using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

internal static class FederationEndpoints
{
    internal static void MapFederation(this IEndpointRouteBuilder routes)
    {
        var admin = routes.MapGroup("/api/federation").RequireScope(Scopes.ManageAccess).RequireScope(Scopes.ManageRouting);
        admin.MapGet("/roles", RolesAsync);
        admin.MapGet("/peers", ListAsync);
        admin.MapPost("/invitations", InviteAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        admin.MapPost("/inspect", InspectAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        admin.MapPost("/peers", PairAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        admin.MapDelete("/peers/{serverId:guid}", RemoveAsync);
        admin.MapPost("/peers/{serverId:guid}/refresh", RefreshAsync);

        var exchange = routes.MapGroup("/api/federation/exchange");
        exchange.MapPost("/inspect", OfferAsync);
        exchange.MapPost("/accept", AcceptAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes));
        exchange.MapPost("/sync", SyncAsync).WithMetadata(new RequestSizeLimitAttribute(FederationProtocol.MaxSyncBytes));
    }

    private static async Task<IResult> RolesAsync(FederationAvailability roles, CancellationToken ct) =>
        Results.Ok(await roles.ReadAsync(ct).ConfigureAwait(false));

    private static async Task<IResult> ListAsync(FederationStore store, FederationSync sync, CancellationToken ct) =>
        Results.Ok((await store.ListExchangeAsync(ct).ConfigureAwait(false)).Select(sync.Answer).ToArray());

    private static async Task<IResult> InviteAsync(
        FederationInvitationRequest request, HttpContext http, FederationStore store,
        FederationAvailability available, TimeProvider time, CancellationToken ct)
    {
        if (FederationProtocol.Address(request.Address) is not { } address
            || FederationProtocol.Normalize(request.Roles) is not { } roles)
        {
            return Refuse(400, "federation-invalid", "enter an HTTPS address and select the roles");
        }

        if (!await available.SupportsAsync(roles, ct).ConfigureAwait(false))
        {
            return UnavailableRole();
        }

        var issuerId = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        var expiresAt = time.GetUtcNow().AddMinutes(15);
        var token = await store.CreateInvitationAsync(Write(roles), expiresAt, ct).ConfigureAwait(false);
        var invitation = FederationProtocol.Encode(new FederationInvitationLink(1, issuerId, address.AbsoluteUri, token));
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { invitation, expiresAt });
    }

    private static async Task<IResult> InspectAsync(
        FederationInspectRequest request, FederationStore store, FederationTransport transport,
        TimeProvider time, CancellationToken ct)
    {
        if (FederationProtocol.Decode(request.Invitation) is not { } link
            || link.ServerId == await store.GetIdentityAsync(ct).ConfigureAwait(false))
        {
            return InvalidInvitation();
        }

        var panel = new Uri(link.Address);
        var reply = await transport.CallAsync<FederationOffer>(panel, "inspect", link.Token, null, ct).ConfigureAwait(false);
        if (ReadOffer(link, reply, time.GetUtcNow()) is not { } offer)
        {
            return RemoteFailure(reply?.Status);
        }

        return Results.Ok(new { address = panel.AbsoluteUri, offer.ServerId, offer.ExpiresAt, offer.Roles });
    }

    private static async Task<IResult> PairAsync(
        FederationPairRequest request, FederationStore store, FederationAvailability available,
        FederationTransport transport, FederationOperations operations, FederationSignatures signatures, FederationSync sync,
        TimeProvider time, CancellationToken ct)
    {
        if (FederationProtocol.Decode(request.Invitation) is not { } link
            || link.ServerId == await store.GetIdentityAsync(ct).ConfigureAwait(false))
        {
            return InvalidInvitation();
        }

        if (FederationProtocol.Address(request.Address) is not { } ownAddress
            || FederationProtocol.Normalize(request.Roles) is not { } roles)
        {
            return Refuse(400, "federation-invalid", "enter an HTTPS address and select the roles");
        }

        if (!await available.SupportsAsync(roles, ct).ConfigureAwait(false))
        {
            return UnavailableRole();
        }

        using var hold = operations.TryHold(link.ServerId);
        if (hold is null)
        {
            return Busy();
        }

        var panel = new Uri(link.Address);
        var rolesJson = Write(roles);
        if (await store.FindPeerAsync(link.ServerId, ct).ConfigureAwait(false) is { } existing
            && (existing.HttpsAddress != panel.AbsoluteUri || existing.RolesJson != rolesJson))
        {
            return AlreadyPaired();
        }

        var reply = await transport.CallAsync<FederationOffer>(panel, "inspect", link.Token, null, ct).ConfigureAwait(false);
        if (ReadOffer(link, reply, time.GetUtcNow()) is not { } offer)
        {
            return RemoteFailure(reply?.Status);
        }

        if (!FederationProtocol.Fits(roles, offer.Roles))
        {
            return Refuse(400, "federation-direction", "the requested roles exceed the invitation");
        }

        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var accept = new FederationAcceptRequest(identity.ServerId, link.ServerId, ownAddress.AbsoluteUri,
            FederationProtocol.Invert(roles), FederationSignatures.PublicKey(identity));
        var receipt = await transport.CallAsync<FederationReceipt>(panel, "accept", link.Token, accept, ct).ConfigureAwait(false);
        if (receipt?.Data?.ServerId != link.ServerId)
        {
            return RemoteFailure(receipt?.Status);
        }

        var credentials = ReadCredentials(receipt.Data.PublicKey, link.Token, signatures);
        if (receipt.Data.PublicKey is not null && credentials is null)
        {
            return RemoteFailure(null);
        }

        if (!await store.AddPeerAsync(link.ServerId, panel.AbsoluteUri, rolesJson, time.GetUtcNow(), ct, credentials).ConfigureAwait(false))
        {
            return AlreadyPaired();
        }

        var peer = await store.FindExchangeAsync(link.ServerId, ct).ConfigureAwait(false);
        return peer is null ? AlreadyPaired() : Results.Ok(sync.Answer(peer));
    }

    private static async Task<IResult> OfferAsync(
        HttpContext http, FederationStore store, TimeProvider time, CancellationToken ct)
    {
        if (InvitationToken(http) is not { } token
            || await store.GetInvitationAsync(token, time.GetUtcNow(), ct).ConfigureAwait(false) is not { } invitation)
        {
            return InvalidInvitation(StatusCodes.Status403Forbidden);
        }

        var serverId = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new FederationOffer(serverId, invitation.ExpiresUtc, FederationProtocol.Invert(Read(invitation.RoleScopeJson))));
    }

    private static async Task<IResult> AcceptAsync(
        FederationAcceptRequest request, HttpContext http, FederationStore store,
        FederationAvailability available, FederationOperations operations, FederationSignatures signatures, TimeProvider time,
        CancellationToken ct)
    {
        if (InvitationToken(http) is not { } token
            || await store.GetInvitationAsync(token, time.GetUtcNow(), ct).ConfigureAwait(false) is not { } invitation)
        {
            return InvalidInvitation(StatusCodes.Status403Forbidden);
        }

        var serverId = await store.GetIdentityAsync(ct).ConfigureAwait(false);
        if (request.IssuerId != serverId || request.ServerId == Guid.Empty || request.ServerId == serverId
            || FederationProtocol.Address(request.Address) is not { } address
            || FederationProtocol.Normalize(request.Roles) is not { } roles)
        {
            return Refuse(400, "federation-invalid", "invalid server identity, address, or roles");
        }

        if (!FederationProtocol.Fits(roles, Read(invitation.RoleScopeJson)))
        {
            return Refuse(403, "federation-direction", "the requested roles exceed the invitation");
        }

        if (!await available.SupportsAsync(roles, ct).ConfigureAwait(false))
        {
            return UnavailableRole();
        }

        using var hold = operations.TryHold(request.ServerId);
        if (hold is null)
        {
            return Busy();
        }

        var credentials = ReadCredentials(request.PublicKey, token, signatures);
        if (request.PublicKey is not null && credentials is null)
        {
            return Refuse(400, "federation-invalid", "invalid server public key");
        }

        var localKey = credentials is null ? null
            : FederationSignatures.PublicKey(await store.GetSigningIdentityAsync(ct).ConfigureAwait(false));
        var result = await store.AcceptInvitationAsync(
            token, request.ServerId, address.AbsoluteUri, Write(roles), time.GetUtcNow(), ct, credentials).ConfigureAwait(false);
        http.Response.Headers.CacheControl = "no-store";
        return result switch
        {
            FederationAcceptResult.Accepted => Results.Ok(new FederationReceipt(serverId, localKey)),
            FederationAcceptResult.PeerExists => AlreadyPaired(),
            _ => InvalidInvitation(StatusCodes.Status403Forbidden),
        };
    }

    private static async Task<IResult> RemoveAsync(
        Guid serverId, FederationStore store, FederationOperations operations, CancellationToken ct)
    {
        using var hold = operations.TryHold(serverId);
        if (hold is null)
        {
            return Busy();
        }

        await store.RevokePeerAsync(serverId, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static string? InvitationToken(HttpContext http) =>
        http.Request.IsHttps
        && AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var header)
        && "Bearer".Equals(header.Scheme, StringComparison.OrdinalIgnoreCase)
        && FederationProtocol.ValidToken(header.Parameter)
            ? header.Parameter
            : null;

    private static FederationOffer? ReadOffer(
        FederationInvitationLink link, FederationReply<FederationOffer>? reply, DateTimeOffset now)
    {
        if (reply?.Data is { } remote && remote.ServerId == link.ServerId && remote.ExpiresAt > now
            && FederationProtocol.Normalize(remote.Roles) is { } roles)
        {
            return remote with { Roles = roles };
        }

        return null;
    }

    private static async Task<IResult> RefreshAsync(
        Guid serverId, FederationStore store, FederationOperations operations, FederationSync sync, CancellationToken ct)
    {
        using var hold = operations.TryHold(serverId);
        if (hold is null)
        {
            return Busy();
        }

        var state = await store.FindExchangeAsync(serverId, ct).ConfigureAwait(false);
        if (state is null)
        {
            return Results.NotFound();
        }

        if (state.Credentials is null)
        {
            return Refuse(409, "federation-link-upgrade", "pair the servers again with a fresh invitation");
        }

        var refreshed = await sync.RefreshAsync(state, ct).ConfigureAwait(false);
        return refreshed is null ? Results.NotFound() : Results.Ok(sync.Answer(refreshed));
    }

    private static async Task<IResult> SyncAsync(
        FederationSignedMessage request, HttpContext http, FederationSync sync, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var reply = await sync.AcceptAsync(request, ct).ConfigureAwait(false);
        return reply.Data is { } data ? Results.Ok(data) : Results.StatusCode(reply.Status);
    }

    private static FederationCredentials? ReadCredentials(string? value, string token, FederationSignatures signatures) =>
        value is not null && signatures.ReadPublicKey(value) is { } key
            ? new FederationCredentials(FederationSignatures.LinkId(token), key) : null;

    private static FederationRole[] Read(string value) =>
        JsonSerializer.Deserialize<FederationRole[]>(value, FederationProtocol.Json) ?? [];

    private static string Write(FederationRole[] roles) => JsonSerializer.Serialize(roles, FederationProtocol.Json);

    private static IResult InvalidInvitation(int status = 400) =>
        Refuse(status, "federation-invitation", "the invitation is invalid, expired, or used by another server");

    private static IResult AlreadyPaired() =>
        Refuse(409, "federation-exists", "a different link to this server already exists");

    private static IResult Busy() =>
        Refuse(409, "federation-busy", "another operation for this server is in progress");

    private static IResult UnavailableRole() =>
        Refuse(409, "federation-role-unavailable", "one of the selected components is not installed");

    private static IResult RemoteFailure(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest => InvalidInvitation(),
        HttpStatusCode.Conflict => Refuse(409, "federation-peer-conflict", "the remote server could not accept this link"),
        _ => Refuse(502, "federation-unreachable", "the remote server did not confirm the invitation"),
    };

    private static IResult Refuse(int status, string error, string message) =>
        Results.Json(new Failure(error, message), statusCode: status);
}

internal sealed class FederationAvailability(ComponentRuntime components, ILogger<FederationAvailability> logger)
{
    internal async Task<string[]> ReadAsync(CancellationToken ct)
    {
        try
        {
            var catalog = await components.ReadAsync(ct).ConfigureAwait(false);
            return
            [
                "amnezia",
                .. catalog.Updates.Installed ? new[] { "updates" } : [],
                .. catalog.Subscriptions.Installed ? new[] { "subscriptions" } : [],
            ];
        }
        catch (Exception ex) when (ex is HostNetworkException or JsonException or IOException or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Federation component status is unavailable");
            return ["amnezia"];
        }
    }

    internal async Task<bool> SupportsAsync(FederationRole[] roles, CancellationToken ct) =>
        roles.All(one => one.Role == "amnezia")
        || Supports(roles, await ReadAsync(ct).ConfigureAwait(false));

    private static bool Supports(FederationRole[] roles, string[] available) =>
        roles.All(one => available.Contains(one.Role, StringComparer.Ordinal));
}
