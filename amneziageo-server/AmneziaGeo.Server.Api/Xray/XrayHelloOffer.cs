using System.Text.Json;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayHelloAnswer(
    string Purpose, Guid Issuer, Guid Node, Guid Profile, string Fingerprint, string Subscription,
    string Nonce, long Revision, DateTimeOffset IssuedAt, string Status, FeatureResponse? Offer);

internal sealed record XrayOfferedProfile(
    Guid Issuer, Guid Node, Guid Profile, string Subscription, string Member, string[] Variants);

internal sealed partial class XrayHelloOffer
{
    private const string Purpose = "xray-hello-response-v1";
    private const int MaxReplyBytes = 8 * 1024 * 1024;
    private readonly AppDbContext _db;
    private readonly FederationStore _store;
    private readonly FederationSignatures _signatures;
    private readonly IXraySubscriptionSource _source;
    private readonly XrayHelloFeatures _features;
    private readonly SubscriptionState _subscriptions;
    private readonly PanelSettings _panel;
    private readonly CertificateSelection _certificates;
    private readonly TimeProvider _clock;
    private readonly ProfileAdmission? _admission;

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
        TimeProvider clock,
        ProfileAdmission? admission = null)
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
        _admission = admission;
    }

    internal async Task<IResult> OfferAsync(
        HttpContext context,
        XrayHelloRequest request,
        CancellationToken ct)
    {
        var path = context.Request.Path.Value;
        if (path is not (XrayHelloLinks.Path or XrayHelloLinks.LegacyPath))
        {
            return Results.NotFound();
        }
        var now = _clock.GetUtcNow();
        if (XrayHelloLinks.Address(context.Request, path) is not { } address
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
        if (row is null && _admission is not null)
        {
            var answer = await PersonalAsync(context, ticket, identity, request.SubscriptionSync, ct).ConfigureAwait(false);
            return answer is null ? Reply("revoked") : Reply("offered", answer);
        }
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
        var published = Uri.TryCreate(subscriptionUrl, UriKind.Absolute, out var subscription)
            && subscription.Scheme == Uri.UriSchemeHttps && settings.IsEnabled;
        var requested = ClientSettingsSnapshot.Requested(context);
        var profileId = ticket.Profile.ToString("D");
        var permission = _admission is null ? AdmissionResult.Open
            : await _admission.ReadAsync("xray", profileId, ct).ConfigureAwait(false);
        var policy = requested ? PublishedSettings.For(issuer, profileId, "xray", row.ClientSettingsJson) : null;
        if (!published && !ProfileRoutes.Requested(context) && policy is null && !permission.Restricted)
        {
            return Reply("unpublished");
        }

        var activating = permission.Restricted && Header(context.Request, "X-AmneziaGeo-Connect");
        var refusal = default(string);
        var query = SubscriptionAnswer.XrayQuery(context.Request) with
        {
            RequiredProfile = row.Id,
            Connect = activating,
            AmneziaGeo = permission.Restricted && published,
            Host = published ? subscription!.Host : host,
            Deny = reason => refusal = reason
        };
        if (activating)
        {
            var client = Header(context.Request, "X-AmneziaGeo-Client");
            var checkedDevice = await _admission!.AdmitAsync("xray", profileId, query.Device, client, false, ct)
                .ConfigureAwait(false);
            if (checkedDevice.Error is { } reason && reason != "access-unavailable")
            {
                return Denied(reason);
            }
        }
        var feed = await _source.ReadXrayAsync(row.Client.SubscriptionId, query, ct).ConfigureAwait(false);
        if (feed is null || !feed.Available)
        {
            return Unavailable();
        }

        var member = feed.Members.SingleOrDefault(item => item.Id == row.Id);
        if (member is null)
        {
            if (activating && refusal is not null)
            {
                return Denied(refusal);
            }
            return Reply("unpublished");
        }

        var variants = member.Links.Select(XrayHelloLinks.Split).Select(item => item.Link)
            .Select(XrayHelloLinks.Fingerprint).Distinct(StringComparer.Ordinal).ToArray();
        var memberId = "xray-" + row.Id.ToString("D");
        var profile = new XrayOfferedProfile(issuer, row.InterfaceId, row.Id, ticket.Subscription, memberId, variants);
        if (permission.Restricted && (member.ExpiresAt is { } ends && ends <= _clock.GetUtcNow()
            || !variants.Contains(ticket.Fingerprint, StringComparer.Ordinal)))
        {
            return Reply("unpublished");
        }
        if (!published)
        {
            if (member.ExpiresAt is { } expiry && expiry <= _clock.GetUtcNow()
                || !variants.Contains(ticket.Fingerprint, StringComparer.Ordinal))
            {
                return Reply("unpublished");
            }

            var routes = ProfileRoutes.Requested(context)
                ? await _features.RoutesAsync(context, row.Id, ct).ConfigureAwait(false)
                : null;
            if (routes is null && policy is null && !permission.Restricted)
            {
                return Reply("unpublished");
            }

            var confirmed = await BindingAsync(ticket.Profile, ct).ConfigureAwait(false);
            if (!Matches(confirmed, ticket, issuer))
            {
                return Reply("revoked");
            }
            if (confirmed is not { Ready: true } || !ReferenceEquals(_subscriptions.Current, settings)
                || requested && confirmed.ClientSettingsJson != row.ClientSettingsJson)
            {
                return Unavailable();
            }

            var standalone = new HelloOfferBuilder();
            standalone.Add("xrayProfile", profile);
            if (permission.Restricted)
            {
                var admission = await ConfirmAsync(context, "xray", profileId, ct).ConfigureAwait(false);
                standalone.Add("admission", admission);
            }
            standalone.Add(ProfileRoutes.Feature, routes);
            standalone.Add(ClientSettingsSnapshot.Feature, policy);
            var result = standalone.Build(row.Client.Name);
            return Reply("offered", result);
        }

        var set = new SubscriptionSet(null, feed);
        var body = SubscriptionAnswer.SetBody(set, "xray", subscription!.AbsolutePath);
        if (body is null)
        {
            return Reply("unpublished");
        }
        var revision = SubscriptionAnswer.Revision(body);
        var memberBody = string.Join('\n', member.Links);
        var configurationRevision = SubscriptionAnswer.ConfigRevision(memberBody);
        var stamp = default(HelloSubscriptionVersion);
        if (request.SubscriptionSync is { IsMixed: true } sync
            && context.RequestServices.GetService<HelloSubscriptions>() is { } subscriptions)
        {
            var restricted = permission.Restricted || sync.IsRouted && member.RequiresDevice;
            stamp = await subscriptions.MixedAsync(
                context, sync, row.Client.SubscriptionId, memberId, restricted, ct).ConfigureAwait(false);
        }

        var managed = stamp?.Managed ?? [];
        var features = await _features.ReadAsync(context, row, identity, ticket.Subscription, now, member.RequiresDevice, managed, ct)
            .ConfigureAwait(false);
        var source = new SubscriptionFeature(subscriptionUrl!, revision, "", ConfigurationRevision: configurationRevision);
        features.Add(FeatureNames.Subscription, source);
        features.Add("xrayProfile", profile);
        features.Add(ClientSettingsSnapshot.Feature, policy);
        features.Add(HelloSubscriptionVersion.Feature, stamp);

        var current = await BindingAsync(ticket.Profile, ct).ConfigureAwait(false);
        if (!Matches(current, ticket, issuer))
        {
            return Reply("revoked");
        }

        if (current is not { Ready: true } || !ReferenceEquals(_subscriptions.Current, settings)
            || requested && current.ClientSettingsJson != row.ClientSettingsJson)
        {
            return Unavailable();
        }

        if (member.ExpiresAt is { } deadline && deadline <= _clock.GetUtcNow())
        {
            return Reply("unpublished");
        }

        if (permission.Restricted)
        {
            var admission = await ConfirmAsync(context, "xray", profileId, ct).ConfigureAwait(false);
            features.Add("admission", admission);
        }
        var offer = features.Build(row.Client.Name);
        return Reply("offered", offer);

        IResult Denied(string error)
        {
            var member = "xray-" + profileId;
            var denied = new XrayOfferedProfile(issuer, ticket.Node, ticket.Profile, ticket.Subscription, member, [ticket.Fingerprint]);
            var status = new Permission(permission.BindDevice, permission.AmneziaGeoOnly, error, null);
            var rejected = new HelloOfferBuilder();
            rejected.Add("xrayProfile", denied);
            rejected.Add("admission", status);
            var response = rejected.Build(row.Client.Name);
            return Reply("offered", response);
        }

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
        PersonalXrayBindings.IndependentConfigurations(_db).AsNoTracking().Include(item => item.Client)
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
