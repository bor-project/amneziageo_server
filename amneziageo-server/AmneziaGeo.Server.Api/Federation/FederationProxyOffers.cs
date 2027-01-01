using System.Globalization;
using System.Net;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationProxyRequest(
    string Purpose,
    Guid Sender,
    Guid Recipient,
    string Link,
    DateTimeOffset SentAt,
    string Nonce,
    ProxyDestination Target,
    long[] Ids);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationProxyResponse(
    string Purpose,
    Guid Sender,
    Guid Recipient,
    string Link,
    DateTimeOffset SentAt,
    string ReplyTo,
    ProxyDestination Target,
    FederationQuicOffer[] Items);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationQuicOffer(
    long Id,
    string Name,
    string Host,
    int Port,
    string Path,
    string ServerName,
    string Pin,
    string Credential,
    bool Anonymous,
    DateTimeOffset Updated);

internal interface IFederationQuicSource
{
    Task<FederationQuicOffer[]> ReadAsync(
        FederationExchangeState peer,
        ProxyDestination target,
        long[] ids,
        CancellationToken ct);
}

internal sealed class FederationProxyOffers
{
    internal const string Role = "proxy";
    private const string Action = "proxy-offer";
    private const string Purpose = "amneziageo-linked-quic-v1";
    private const int RequestBytes = 4096;
    private const int ReplyBytes = 48 * 1024;
    private readonly FederationStore _store;
    private readonly FederationSignatures _signatures;
    private readonly IFederationTransport _transport;
    private readonly IFederationQuicSource _source;
    private readonly TimeProvider _time;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationProxyOffers(
        FederationStore store,
        FederationSignatures signatures,
        IFederationTransport transport,
        IFederationQuicSource source,
        TimeProvider time)
    {
        _store = store;
        _signatures = signatures;
        _transport = transport;
        _source = source;
        _time = time;
    }

    internal static void Map(IEndpointRouteBuilder routes)
    {
        var limit = new RequestSizeLimitAttribute(FederationProtocol.MaxBodyBytes);
        routes.MapPost("/api/federation/exchange/" + Action, HandleAsync).WithMetadata(limit);
    }

    private static async Task<IResult> HandleAsync(
        FederationSignedMessage request,
        FederationProxyOffers offers,
        HttpContext http,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!http.Request.IsHttps)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var reply = await offers.AcceptAsync(request, ct).ConfigureAwait(false);
        return reply is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(reply);
    }

    internal async Task<FederationSignedMessage?> AcceptAsync(
        FederationSignedMessage request,
        CancellationToken ct)
    {
        if (request.SenderId == Guid.Empty)
        {
            return null;
        }

        var peer = await _store.FindExchangeAsync(request.SenderId, ct).ConfigureAwait(false);
        if (peer is not { Credentials: { } link } || !CanSend(peer))
        {
            return null;
        }

        var command = _signatures.VerifyDocument<FederationProxyRequest>(request, peer, RequestBytes);
        var now = _time.GetUtcNow();
        if (command is not { Purpose: Purpose, Ids.Length: > 0 and <= FederationCatalogContract.MaxItems }
            || command.Sender != request.SenderId || command.Link != link.LinkId
            || !FederationSignatures.Fresh(command.SentAt, now) || !FederationSignatures.ValidNonce(command.Nonce)
            || command.Ids.Any(id => id <= 0) || command.Ids.Distinct().Count() != command.Ids.Length
            || !TryTarget(command.Target?.Host, command.Target?.Port, out var target) || command.Target != target)
        {
            return null;
        }

        var identity = await _store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        if (command.Recipient != identity.ServerId)
        {
            return null;
        }

        var items = await _source.ReadAsync(peer, target, command.Ids, ct).ConfigureAwait(false);
        var current = await _store.FindExchangeAsync(peer.Peer.Id, ct).ConfigureAwait(false);
        if (current is not { Credentials: { } active } || active.LinkId != link.LinkId
            || current.Policy.Revision != peer.Policy.Revision || !CanSend(current))
        {
            return null;
        }

        var sentAt = _time.GetUtcNow();
        var answer = new FederationProxyResponse(Purpose, identity.ServerId, command.Sender, link.LinkId,
            sentAt, command.Nonce, target, items);
        return FederationSignatures.SignDocument(identity, answer);
    }

    internal async Task<ProxyItemV2[]> RequestAsync(
        FederationExchangeState peer,
        FederationSigningIdentity identity,
        Uri address,
        ProxyDestination target,
        IReadOnlyDictionary<long, FederationCatalogItem> advertised,
        CancellationToken ct)
    {
        var link = peer.Credentials!;
        var now = _time.GetUtcNow();
        var nonce = FederationSignatures.NewNonce();
        var ids = advertised.Keys.ToArray();
        var request = new FederationProxyRequest(Purpose, identity.ServerId, peer.Peer.Id, link.LinkId,
            now, nonce, target, ids);
        var signed = FederationSignatures.SignDocument(identity, request);
        var reply = await _transport.CallAsync<FederationSignedMessage>(address, Action, null, signed, ct, ReplyBytes)
            .ConfigureAwait(false);
        if (reply?.Status != HttpStatusCode.OK)
        {
            return [];
        }

        var response = _signatures.VerifyDocument<FederationProxyResponse>(reply.Data, peer, ReplyBytes * 3 / 4 - 512);
        now = _time.GetUtcNow();
        if (response is not { Purpose: Purpose, Items.Length: <= FederationCatalogContract.MaxItems }
            || response.Sender != peer.Peer.Id || response.Recipient != identity.ServerId
            || response.Link != link.LinkId || response.ReplyTo != nonce || response.Target != target
            || !FederationSignatures.Fresh(response.SentAt, now)
            || response.Items.Any(item => item is null)
            || response.Items.Select(item => item.Id).Distinct().Count() != response.Items.Length)
        {
            return [];
        }

        var items = new List<ProxyItemV2>();
        var quic = new ProxyQuic(1, "webtransport", "framed-stream");
        var targets = new ProxyTargets(true, [target]);
        foreach (var item in response.Items)
        {
            if (!advertised.TryGetValue(item.Id, out var metadata) || !Matches(item, metadata, now)
                || !ProxyTargetRules.TryHost(item.Host, out var host) || !ProxyTargetRules.TryHost(item.ServerName, out var serverName))
            {
                continue;
            }

            var id = FormattableString.Invariant($"linked-{peer.Peer.Id:N}-{item.Id}");
            var tls = new ProxyTlsV2(true, serverName, item.Pin);
            var auth = new ProxyAuth("bearer", item.Credential);
            var offer = new ProxyItemV2(id, item.Name, "quic", host, item.Port, item.Path,
                tls, auth, item.Updated, Http: null, Quic: quic, Targets: targets, Scope: "selected", Anonymous: item.Anonymous);
            items.Add(offer);
        }

        return [.. items];
    }

    internal static bool CanSend(FederationExchangeState peer) =>
        peer.Credentials is not null && peer.Error != "unauthorized"
        && peer.Policy.Roles.Any(role => role is { Role: Role, SendCatalog: true, PublishToClients: true })
        && FederationReplicaSync.Direction(peer, Role) is "send" or "both";

    internal static bool TryTarget(string? value, int? port, out ProxyDestination target)
    {
        target = default!;
        if (!ProxyTargetRules.TryHost(value, out var host) || FederationCatalogContract.Host(host) != host
            || port is not (> 0 and <= 65535))
        {
            return false;
        }

        target = new ProxyDestination(host, port.Value);
        return true;
    }

    internal static bool Matches(FederationQuicOffer item, FederationCatalogItem metadata, DateTimeOffset now) =>
        item.Name is { Length: > 0 and <= 64 } && !string.IsNullOrWhiteSpace(item.Name) && !item.Name.Any(char.IsControl)
        && item.Host == metadata.Address && item.Port == metadata.Port
        && item.Path is { Length: > 0 and <= 64 } && !item.Path.Equals("api", StringComparison.OrdinalIgnoreCase)
        && item.Path.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
        && ProxyTargetRules.TryHost(item.ServerName, out _)
        && item.Pin is not null && (item.Pin.Length == 0 || FederationCatalogContract.FileDigest(item.Pin))
        && item.Updated <= now + FederationSignatures.MessageLifetime
        && item.Credential is not null && (item.Anonymous ? item.Credential.Length == 0
            : Guid.TryParseExact(item.Credential, "D", out var credential) && credential != Guid.Empty
                && ProxyAccess.IsNamedCredential(item.Credential));

    internal static long Id(FederationCatalogItem item) =>
        long.Parse(item.Id, NumberStyles.None, CultureInfo.InvariantCulture);
}
