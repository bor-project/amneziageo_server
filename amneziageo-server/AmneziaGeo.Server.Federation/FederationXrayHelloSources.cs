using System.Buffers.Text;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record XrayMirrorPass(
    string Purpose, Guid Issuer, Guid Recipient, string Link, string Role, bool PublicOnly,
    string Grant, Guid Node, Guid Profile, string Subscription, string Address, DateTimeOffset ExpiresAt);

internal sealed record XrayMirrorSource(
    Guid Server, string Role, string View, string Address, string SigningKey,
    DateTimeOffset ExpiresAt, FederationSignedMessage Pass);

internal sealed record XrayMirrorRequest(FederationSignedMessage? Pass, string? Nonce);

internal sealed record XrayMirrorAnswer(
    string Purpose, Guid Issuer, Guid Server, string Link, string Role, Guid Node, Guid Profile, string Subscription,
    string Nonce, long Revision, DateTimeOffset IssuedAt, string View, FederationXrayProfile[]? Profiles,
    FederationPublicXrayProfile? Projection, string? ConfigurationRevision);

internal sealed class FederationXrayHelloSources
{
    internal const string Path = "/api/federation/xray/source";
    private const string Purpose = "xray-hello-source-v1";
    private const string ResponsePurpose = "xray-hello-source-response-v1";
    private const int MaxSources = 16;
    private readonly FederationStore _store;
    private readonly IFederationAvailability _available;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationXrayHelloSources(FederationStore store, IFederationAvailability available)
    {
        _store = store;
        _available = available;
    }

    internal async Task<XrayMirrorSource[]> OfferAsync(
        FederationSigningIdentity identity,
        XrayConfigurationEntity profile,
        string subscription,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var matches = new List<XrayMirrorSource>();
        var states = await _store.ListExchangeAsync(ct).ConfigureAwait(false);
        foreach (var state in states)
        {
            if (state.Credentials is not { } link || state.Error == "unauthorized"
                || state.LastSuccessAt is not { } success || success + FederationSync.CacheLifetime <= now
                || FederationProtocol.Address(state.Peer.HttpsAddress) is not { } origin)
            {
                continue;
            }

            var address = new Uri(origin, Path[1..]).AbsoluteUri;
            var key = Base64Url.EncodeToString(link.PeerKey);
            var expires = success + FederationSync.CacheLifetime;
            foreach (var policy in state.Policy.Roles.Where(role => role.PublishToClients && (role.Role is "subscriptions" or "amnezia")))
            {
                var role = policy.Role;
                if (!FederationReplicaSync.CanSendPublic(state, role)
                    || !await _available.HasAsync(role, ct).ConfigureAwait(false))
                {
                    continue;
                }

                var id = role == "subscriptions" ? profile.ClientId : profile.Id;
                foreach (var publicOnly in new[] { false, true })
                {
                    if (!publicOnly && !FederationReplicaSync.CanSendOriginals(state, role))
                    {
                        continue;
                    }

                    var grants = await _store.GetXrayGrantsAsync(state.Peer.Id, link.LinkId, role, publicOnly, ct)
                        .ConfigureAwait(false);
                    var grant = grants.SingleOrDefault(item => item.Id == id && item.SubscriptionId == profile.Client.SubscriptionId);
                    if (grant is null)
                    {
                        continue;
                    }

                    var token = Base64Url.EncodeToString(grant.TokenHash);
                    var pass = new XrayMirrorPass(Purpose, identity.ServerId, state.Peer.Id, link.LinkId, role, publicOnly,
                        token, profile.InterfaceId, profile.Id, subscription, address, expires);
                    var signed = FederationSignatures.SignDocument(identity, pass);
                    var view = View(publicOnly);
                    var source = new XrayMirrorSource(state.Peer.Id, role, view, address, key, expires, signed);
                    matches.Add(source);
                    if (matches.Count == MaxSources)
                    {
                        return [.. matches];
                    }
                }
            }
        }

        return [.. matches];
    }

    internal static void Map(
        IEndpointRouteBuilder routes,
        Func<HttpContext, SubscriptionSettings> subscriptions,
        bool configs)
    {
        var limit = new RequestSizeLimitAttribute(4096);
        routes.MapPost(Path, (HttpContext http, XrayMirrorRequest request, CancellationToken ct) =>
        {
            var settings = subscriptions(http);
            return ReadAsync(http, request, settings, configs, ct);
        }).WithMetadata(limit);
    }

    private static async Task<IResult> ReadAsync(
        HttpContext context,
        XrayMirrorRequest request,
        SubscriptionSettings settings,
        bool configs,
        CancellationToken ct)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        if (!context.Request.IsHttps || !FederationSignatures.ValidNonce(request.Nonce)
            || request.Pass is not { SenderId: var issuer } signed || issuer == Guid.Empty
            || settings.Domains.Count > 0 && !settings.Domains.Contains(context.Request.Host.Host, StringComparer.OrdinalIgnoreCase))
        {
            return Results.NotFound();
        }

        var services = context.RequestServices;
        var clock = services.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();
        var store = services.GetRequiredService<FederationStore>();
        var state = await store.FindExchangeAsync(issuer, ct).ConfigureAwait(false);
        var signatures = services.GetRequiredService<FederationSignatures>();
        var origin = UriHelper.BuildAbsolute("https", context.Request.Host, context.Request.PathBase);
        var baseAddress = FederationProtocol.Address(origin);
        var address = baseAddress is null ? null : new Uri(baseAddress, Path[1..]).AbsoluteUri;
        if (state?.Credentials is not { } link || state.Error == "unauthorized" || address is null
            || signatures.VerifyDocument<XrayMirrorPass>(signed, state, 2048) is not { Purpose: Purpose } pass
            || pass.Issuer != issuer || pass.Link != link.LinkId || pass.Address != address
            || pass.Node == Guid.Empty || pass.Profile == Guid.Empty
            || pass.ExpiresAt <= now || pass.ExpiresAt > now + FederationSync.CacheLifetime + FederationSignatures.MessageLifetime
            || pass.Role is not ("subscriptions" or "amnezia")
            || pass.Role == "subscriptions" && !settings.IsEnabled || pass.Role == "amnezia" && !configs
            || !FederationProtocol.ValidToken(pass.Grant) || !Base64Url.IsValid(pass.Grant)
            || FederationReplicaSync.Direction(state, pass.Role) is not ("receive" or "both")
            || pass.Recipient != await store.GetIdentityAsync(ct).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        var available = services.GetRequiredService<IFederationAvailability>();
        if (!await available.HasAsync(pass.Role, ct).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        var grant = Base64Url.DecodeFromChars(pass.Grant);
        var cutoff = now - FederationReplicaSync.CacheLifetime;
        var snapshot = await store.FindVersionedReplicaAsync(grant, cutoff, ct, pass.Role, pass.PublicOnly, pass.Issuer, pass.Link)
            .ConfigureAwait(false);
        var protection = services.GetRequiredService<FederationReplicaProtection>();
        var logger = services.GetRequiredService<ILogger<FederationXrayHelloSources>>();
        now = clock.GetUtcNow();
        if (snapshot is not { } held || held.Revision <= 0 || pass.ExpiresAt <= now
            || FederationReplicaDelivery.ReadCached(held.Replica, protection, logger, now) is not { IsXrayFormat: true } document)
        {
            return Results.NotFound();
        }

        var answer = Project(pass, document, held.Revision, now, request.Nonce!);
        if (answer is null)
        {
            return Results.NotFound();
        }

        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var signedAnswer = FederationSignatures.SignDocument(identity, answer);
        return Results.Json(signedAnswer, FederationProtocol.Json);
    }

    internal static XrayMirrorAnswer? Project(
        XrayMirrorPass pass,
        FederationReplicaDocument document,
        long revision,
        DateTimeOffset now,
        string nonce)
    {
        if (pass.PublicOnly)
        {
            var profile = document.PublicXray?.SingleOrDefault(item => item.Id == pass.Profile && item.Active(now));
            return profile is null ? null : Answer(null, profile, null);
        }

        var member = document.Xray?.SingleOrDefault(item => item.Id == pass.Profile && item.Active(now));
        if (member is null)
        {
            return null;
        }

        var profiles = pass.Role == "subscriptions" ? OrderedProfiles(document, now) : [member];
        var lines = string.Join('\n', member.Links);
        var configurationRevision = SubscriptionAnswer.ConfigRevision(lines);
        return Answer(profiles, null, configurationRevision);

        XrayMirrorAnswer Answer(FederationXrayProfile[]? members, FederationPublicXrayProfile? projection, string? memberRevision)
        {
            var view = View(pass.PublicOnly);
            return new XrayMirrorAnswer(
                ResponsePurpose, pass.Issuer, pass.Recipient, pass.Link, pass.Role, pass.Node, pass.Profile, pass.Subscription,
                nonce, revision, now, view, members, projection, memberRevision);
        }
    }

    private static FederationXrayProfile[] OrderedProfiles(FederationReplicaDocument document, DateTimeOffset now)
    {
        var profiles = document.Xray!.Where(item => item.Active(now)).ToArray();
        if (document.Order is not { Length: > 0 } order)
        {
            return profiles;
        }

        var byId = profiles.ToDictionary(item => "xray-" + item.Id.ToString("D"), StringComparer.Ordinal);
        return [.. order.Where(byId.ContainsKey).Select(id => byId[id])];
    }

    private static string View(bool publicOnly) => publicOnly ? "public" : "full";
}
