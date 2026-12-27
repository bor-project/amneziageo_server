using System.Buffers.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;

namespace AmneziaGeo.Server.Api.Outbounds;

internal sealed record XrayOutboundRequest(
    string? Name,
    string? Link,
    Guid? Peer,
    bool IsEnabled = true,
    string? Probe = null,
    bool ClosePrivate = true,
    int? ProbeEvery = null,
    IReadOnlyList<string>? Dns = null);

public static partial class OutboundEndpoints
{
    private sealed record XraySaveContext(
        HttpContext Http, OutboundStore Store, OutboundHost Host, ProbeRunner Probe, RouteApplier Routes, CancellationToken Cancellation);

    private static void MapXrayOutbounds(RouteGroupBuilder writing)
    {
        const int requestBytes = 16 * 1024;
        var size = new RequestSizeLimitAttribute(requestBytes);
        writing.MapPost("/xray", (XrayOutboundRequest request, [AsParameters] XraySaveContext context) =>
            SaveXrayAsync(null, request, context)).WithMetadata(size).Recheck(ServiceChanges.Routing);
        writing.MapPut("/xray/{id:long}", (long id, XrayOutboundRequest request, [AsParameters] XraySaveContext context) =>
            SaveXrayAsync(id, request, context)).WithMetadata(size).Recheck(ServiceChanges.Routing);
    }

    private static async Task<IResult> SaveXrayAsync(long? id, XrayOutboundRequest request, XraySaveContext input)
    {
        var ct = input.Cancellation;
        input.Http.Response.Headers.CacheControl = "no-store";
        var name = request.Name?.Trim() ?? "";
        var text = request.Link?.Trim() ?? "";
        using var hold = await input.Host.HoldAsync(ct).ConfigureAwait(false);
        var held = id is { } existing ? await input.Store.FindAsync(existing, ct).ConfigureAwait(false) : null;
        if (id.HasValue && held is not { Kind: OutboundKind.Xray })
        {
            return Refuse(404, "unknown-outbound", "the Xray outbound does not exist");
        }

        var profile = text.Length == 0 ? null : XrayOutboundProfile.Read(text);
        if (profile is null && (held is null || text.Length != 0))
        {
            return Refuse(400, "xray-outbound-config", "enter a VLESS, VMess or Trojan link with a supported REALITY transport");
        }

        if (held is not null && held.XrayPeer != request.Peer)
        {
            return Refuse(409, "xray-outbound-access", "the Xray outbound belongs to another server");
        }

        var peerLink = "";
        var services = input.Http.RequestServices;
        if (request.Peer is { } peer)
        {
            var federation = services.GetRequiredService<FederationStore>();
            var signatures = services.GetRequiredService<FederationSignatures>();
            var state = await federation.FindExchangeAsync(peer, ct).ConfigureAwait(false);
            if (state?.Credentials is not { } link || state.Error == "unauthorized"
                || !state.Policy.Roles.Any(role => role.Role == "amnezia" && role.ReceiveCatalog)
                || held is not null && held.XrayPeerLink != link.LinkId && profile is null
                || profile is not null && !VerifyExport(text, peer, link, signatures))
            {
                return Refuse(409, "xray-outbound-access", "pair the server, permit receiving VPN configurations and use its exported Xray link");
            }

            peerLink = link.LinkId;
        }

        var protection = services.GetRequiredService<IDataProtectionProvider>();
        var protector = protection.CreateProtector(XrayOutboundRuntime.CredentialPurpose);
        var credential = profile is null ? held!.XrayCredential : protector.Protect(text);
        var target = string.IsNullOrWhiteSpace(request.Probe)
            ? held?.Probe ?? ProbeDefaults.Address
            : request.Probe.Trim();
        var draft = (held ?? new OutboundConfig { Name = name, Kind = OutboundKind.Xray }) with
        {
            Name = name,
            XrayCredential = credential,
            XrayPeer = request.Peer,
            XrayPeerLink = peerLink,
            XrayAllowed = true,
            Host = profile?.Host ?? held!.Host,
            Port = profile?.Port ?? held!.Port,
            IsEnabled = request.IsEnabled,
            ClosePrivate = request.ClosePrivate,
            Mtu = 1400,
            Probe = target,
            ProbeEvery = request.ProbeEvery ?? held?.ProbeEvery ?? ProbeDefaults.Every,
            Dns = request.Dns ?? held?.Dns ?? [],
        };
        var saved = id is { } changing
            ? await input.Store.ChangeAsync(changing, draft, ct).ConfigureAwait(false)
            : await input.Store.AddAsync(draft, ct).ConfigureAwait(false);
        if (!saved.IsOk)
        {
            return Explain(saved);
        }

        if (held is not null && held.Name != saved.Record!.Name)
        {
            await input.Host.WithdrawAsync(held, ct).ConfigureAwait(false);
        }

        var current = saved.Record!;
        var stateAfter = await input.Host.ApplyAsync(current, ct).ConfigureAwait(false);
        if (stateAfter.HasLink)
        {
            await input.Probe.RunAsync(current, ct).ConfigureAwait(false);
            stateAfter = input.Host.State(current);
        }

        await FirewallAsync(input.Store, input.Host, input.Routes, ct).ConfigureAwait(false);
        var answer = OutboundAnswers.Outbound(current, stateAfter, false);
        return Results.Ok(answer);
    }

    internal static bool VerifyExport(string text, Guid peer, FederationCredentials link, FederationSignatures signatures)
    {
        var (original, encoded) = XrayHelloLinks.Split(text);
        if (encoded is null)
        {
            return false;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(encoded);
            var signed = JsonSerializer.Deserialize<FederationSignedMessage>(bytes, FederationProtocol.Json);
            if (signed?.SenderId != peer)
            {
                return false;
            }

            var ticket = signatures.VerifyDocument<XrayHelloTicket>(signed, link.PeerKey, XrayHelloLinks.MaxTicketBytes);
            var fingerprint = XrayHelloLinks.Fingerprint(original);
            return ticket is { Purpose: XrayHelloLinks.Purpose } && ticket.Fingerprint == fingerprint;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
