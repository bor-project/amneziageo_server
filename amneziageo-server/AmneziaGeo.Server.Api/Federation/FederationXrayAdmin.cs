using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record FederationXrayGrantRequest(Guid[]? Ids, Guid[]? ExpectedIds, string? ExpectedLinkVersion);
internal sealed record FederationXrayGrantAnswer(Guid[] Ids, FederationXrayChoice[] Choices, int Limit, string LinkVersion);
internal sealed record FederationXrayLink(Guid Id, string Url, string? XrayUrl);

internal static partial class FederationReplicaAdmin
{
    private static async Task<IResult> ReadXrayAsync(
        Guid serverId,
        string? role,
        string? view,
        HttpContext http,
        FederationStore store,
        IFederationAvailability available,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        var kind = role ?? "subscriptions";
        var publicOnly = view == "public";
        if (!ReplicaRole(kind) || !ReplicaView(view)
            || await store.FindExchangeAsync(serverId, ct).ConfigureAwait(false) is not { Credentials: { } link } state
            || !CanSend(state, kind, publicOnly) || !await available.HasAsync(kind, ct).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        var grants = await store.GetXrayGrantsAsync(serverId, link.LinkId, kind, publicOnly, ct).ConfigureAwait(false);
        var ids = grants.Select(item => item.Id).ToArray();
        var choices = await store.ReadXrayChoicesAsync(kind, ct).ConfigureAwait(false);
        var limit = await store.XrayGrantLimitAsync(serverId, link.LinkId, kind, publicOnly, ct).ConfigureAwait(false);
        var version = LinkVersion(link.LinkId, state.Policy.Revision, kind, publicOnly);
        return Results.Ok(new FederationXrayGrantAnswer(ids, choices, limit, version));
    }

    private static async Task<IResult> SaveXrayAsync(
        Guid serverId,
        string? role,
        string? view,
        FederationXrayGrantRequest request,
        HttpContext http,
        FederationStore store,
        IFederationAvailability available,
        FederationOperations operations,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps)
        {
            return Refuse(403, "federation-replica-https", "manage replication using HTTPS");
        }

        var kind = role ?? "subscriptions";
        var publicOnly = view == "public";
        if (!ReplicaRole(kind) || !ReplicaView(view) || request.Ids is not { } selected || request.ExpectedIds is not { } expected
            || !ValidXrayIds(selected) || !ValidXrayIds(expected))
        {
            return Refuse(400, "federation-replica-selection", "select eligible configurations within the allowed limit");
        }

        using var hold = operations.TryHold(serverId);
        if (hold is null)
        {
            return Refuse(409, "federation-busy", "another operation for this server is in progress");
        }

        if (await store.FindExchangeAsync(serverId, ct).ConfigureAwait(false) is not { Credentials: { } link } state
            || !CanSend(state, kind, publicOnly) || !await available.HasAsync(kind, ct).ConfigureAwait(false)
            || FederationProtocol.Address(state.Peer.HttpsAddress) is not { } address)
        {
            return Results.NotFound();
        }

        var version = LinkVersion(link.LinkId, state.Policy.Revision, kind, publicOnly);
        if (!string.Equals(request.ExpectedLinkVersion, version, StringComparison.Ordinal))
        {
            return Changed();
        }

        var saved = await store.SetXrayGrantsAsync(serverId, link.LinkId, state.Policy.Revision, kind, publicOnly, selected, expected, ct)
            .ConfigureAwait(false);
        if (saved is null)
        {
            return Changed();
        }

        if (saved.Length != 0 || selected.Length != expected.Length)
        {
            http.RequestServices.GetService<FederationChanges>()?.Selected(serverId, link.LinkId, kind);
        }

        var links = saved.Select(item => XrayLink(address, kind, publicOnly, item)).ToArray();
        return Results.Ok(new { Ids = selected, Links = links });
    }

    private static FederationXrayLink XrayLink(Uri address, string role, bool publicOnly, FederationXrayMintedGrant item)
    {
        var prefix = "api/federation";
        if (publicOnly)
        {
            var resource = role == "amnezia" ? "configs" : role;
            var url = new Uri(address, $"{prefix}/public/{resource}/{item.Token}").AbsoluteUri;
            return new FederationXrayLink(item.Id, url, null);
        }

        if (role == "amnezia")
        {
            var url = new Uri(address, $"{prefix}/xray/configs/{item.Token}").AbsoluteUri;
            return new FederationXrayLink(item.Id, url, null);
        }

        var path = $"{prefix}/subscriptions/{item.Token}";
        var mixed = new Uri(address, path + "?format=mixed").AbsoluteUri;
        var xray = new Uri(address, path + "?format=xray").AbsoluteUri;
        return new FederationXrayLink(item.Id, mixed, xray);
    }

    private static bool ValidXrayIds(Guid[] ids) =>
        ids.Length <= FederationStore.MaxReplicaGrants && !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Length;
}
