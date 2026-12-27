using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayHelloAnswer(
    string Purpose, Guid Issuer, Guid Node, Guid Profile, string Fingerprint, string Subscription,
    string Nonce, long Revision, DateTimeOffset IssuedAt, string Status, FeatureResponse? Offer);

internal sealed record XrayOfferedProfile(
    Guid Issuer, Guid Node, Guid Profile, string Subscription, string Member, string[] Variants);

internal sealed class XrayHelloOffer
{
    private const string Purpose = "xray-hello-response-v1";
    private const int MaxReplyBytes = 512 * 1024;
    private static readonly string Version = typeof(XrayHelloOffer).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    private readonly AppDbContext _db;
    private readonly FederationStore _store;
    private readonly FederationSignatures _signatures;
    private readonly IXraySubscriptionSource _source;
    private readonly XrayHelloFeatures _features;
    private readonly SubscriptionState _subscriptions;
    private readonly PanelSettings _panel;
    private readonly CertificateSelection _certificates;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayHelloOffer(
        AppDbContext db,
        FederationStore store,
        FederationSignatures signatures,
        IXraySubscriptionSource source,
        XrayHelloFeatures features,
        SubscriptionState subscriptions,
        PanelSettings panel,
        CertificateSelection certificates,
        TimeProvider clock)
    {
        _db = db;
        _store = store;
        _signatures = signatures;
        _source = source;
        _features = features;
        _subscriptions = subscriptions;
        _panel = panel;
        _certificates = certificates;
        _clock = clock;
    }

    internal static void MapHello(IEndpointRouteBuilder routes)
    {
        var limit = new RequestSizeLimitAttribute(4096);
        routes.MapPost(XrayHelloLinks.Path, ReadAsync).WithMetadata(limit);
    }

    private static Task<IResult> ReadAsync(
        XrayHelloRequest request,
        HttpContext context,
        XrayHelloOffer hello,
        CancellationToken ct)
    {
        SetHeaders(context);
        return hello.OfferAsync(context, request, ct);
    }

    internal async Task<IResult> OfferAsync(HttpContext context, XrayHelloRequest request, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (XrayHelloLinks.Address(context.Request) is not { } address
            || !FederationSignatures.ValidNonce(request.Nonce)
            || request.Ticket is not { SenderId: var issuer } signed
            || issuer == Guid.Empty || issuer != await _store.GetIdentityAsync(ct).ConfigureAwait(false))
        {
            return Results.NotFound();
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var key = FederationSignatures.PublicKey(identity);
        var publicKey = _signatures.ReadPublicKey(key);
        if (publicKey is null || _signatures.VerifyDocument<XrayHelloTicket>(signed, publicKey, 2048) is not
            { Purpose: XrayHelloLinks.Purpose } ticket
            || ticket.SigningKey != key || ticket.Address != address
            || ticket.Node == Guid.Empty || ticket.Profile == Guid.Empty || !ValidDigest(ticket.Fingerprint))
        {
            return Results.NotFound();
        }

        var row = await BindingAsync(ticket.Profile, ct).ConfigureAwait(false);
        if (!Matches(row, ticket, identity.ServerId))
        {
            return Reply("revoked");
        }

        if (!row!.Ready)
        {
            return Unavailable();
        }

        var settings = _subscriptions.Current;
        var host = context.Request.Host.Host;
        var subscriptionUrl = SubscriptionAnswer.XrayAddress(settings, _panel, true, host, row.Client.SubscriptionId, _certificates);
        if (!settings.IsEnabled || !Uri.TryCreate(subscriptionUrl, UriKind.Absolute, out var subscription)
            || subscription.Scheme != Uri.UriSchemeHttps)
        {
            return Reply("unpublished");
        }

        var feed = await _source.ReadXrayAsync(row.Client.SubscriptionId, ct).ConfigureAwait(false);
        if (feed is null || !feed.Available)
        {
            return Unavailable();
        }

        var member = feed.Members.SingleOrDefault(item => item.Id == row.Id);
        if (member is null)
        {
            return Reply("unpublished");
        }

        var set = new SubscriptionSet(null, feed);
        var body = SubscriptionAnswer.SetBody(set, "xray", subscription.AbsolutePath);
        if (body is null)
        {
            return Reply("unpublished");
        }
        var revision = SubscriptionAnswer.Revision(body);
        var memberBody = string.Join('\n', member.Links);
        var configurationRevision = SubscriptionAnswer.ConfigRevision(memberBody);
        var features = await _features.ReadAsync(context, row, identity, ticket.Subscription, now, ct).ConfigureAwait(false);
        var variants = member.Links.Select(XrayHelloLinks.Fingerprint).Distinct(StringComparer.Ordinal).ToArray();
        var memberId = "xray-" + row.Id.ToString("D");
        features[FeatureNames.Subscription] = new SubscriptionFeature(subscriptionUrl, revision, "", ConfigurationRevision: configurationRevision);
        features["xrayProfile"] = new XrayOfferedProfile(issuer, row.InterfaceId, row.Id, ticket.Subscription, memberId, variants);

        var current = await BindingAsync(ticket.Profile, ct).ConfigureAwait(false);
        if (!Matches(current, ticket, issuer))
        {
            return Reply("revoked");
        }

        if (current is not { Ready: true } || !ReferenceEquals(_subscriptions.Current, settings))
        {
            return Unavailable();
        }

        if (member.ExpiresAt is { } deadline && deadline <= _clock.GetUtcNow())
        {
            return Reply("unpublished");
        }

        var offer = new FeatureResponse(FeatureNames.Server, Version, row.Client.Name, features);
        return Reply("offered", offer);

        IResult Reply(string status, FeatureResponse? offer = null)
        {
            var answer = new XrayHelloAnswer(Purpose, issuer, ticket.Node, ticket.Profile, ticket.Fingerprint,
                ticket.Subscription, request.Nonce!, now.ToUnixTimeMilliseconds(), now, status, offer);
            return Signed(identity, answer);
        }
    }

    internal static IResult Signed<T>(FederationSigningIdentity identity, T answer)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(answer, FederationProtocol.Json);
        if (bytes.Length > MaxReplyBytes)
        {
            return Unavailable();
        }

        var signed = FederationSignatures.SignBytes(identity, bytes);
        return Results.Json(signed, FederationProtocol.Json);
    }

    internal static void SetHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
    }

    private Task<XrayConfigurationEntity?> BindingAsync(Guid id, CancellationToken ct) =>
        _db.XrayConfigurations.AsNoTracking().Include(item => item.Client)
            .SingleOrDefaultAsync(item => item.Id == id, ct);

    private static bool Matches(XrayConfigurationEntity? row, XrayHelloTicket ticket, Guid issuer)
    {
        if (row is null || row.InterfaceId != ticket.Node)
        {
            return false;
        }

        var subscription = LinkedProfileAccess.Subscription(issuer, row.Client.SubscriptionId);
        var credential = SubscriptionAnswer.ConfigRevision(row.Client.Credential);
        return ticket.Subscription == subscription && ticket.Credential == credential;
    }

    private static IResult Unavailable() =>
        Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

    private static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit);
}
