using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayHelloTicket(
    string Purpose, string Address, string SigningKey, Guid Node, Guid Profile,
    string Fingerprint, string Subscription, string Credential);

internal sealed record XrayHelloRequest(
    FederationSignedMessage? Ticket,
    string? Nonce,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    HelloSubscriptionProbe? SubscriptionSync = null);

internal static class XrayHelloLinks
{
    internal const string Path = HelloEndpoint.Path;
    internal const string LegacyPath = "/api/xray/hello";
    internal const string Parameter = "ag-hello";
    internal const string Purpose = "xray-hello-ticket-v1";
    internal const int MaxTicketBytes = 2048;
    private const int MaxEncodedLength = 4096;

    internal static string? Address(
        HttpRequest request,
        string path = Path)
    {
        if (!request.IsHttps || !request.Host.HasValue)
        {
            return null;
        }

        var root = UriHelper.BuildAbsolute("https", request.Host, request.PathBase);
        var origin = FederationProtocol.Address(root);
        var resource = path[1..];
        return origin is null ? null : new Uri(origin, resource).AbsoluteUri;
    }

    internal static async Task<IReadOnlyList<XrayConfigurationView>> ExportAsync(
        IReadOnlyList<XrayConfigurationView> rows,
        HttpContext context,
        CancellationToken ct)
    {
        var services = context.RequestServices;
        if (Address(context.Request) is not { } address)
        {
            return rows;
        }

        var ids = rows.Where(row => row.Ready && row.Links.Length > 0)
            .Select(row => row.Id).ToArray();
        if (ids.Length == 0)
        {
            return rows;
        }

        var db = services.GetRequiredService<AppDbContext>();
        var bindings = await PersonalXrayBindings.IndependentConfigurations(db).AsNoTracking()
            .Where(row => ids.Contains(row.Id) && row.Ready)
            .Select(row => new { row.Id, row.ClientId, row.InterfaceId, row.Client.SubscriptionId, row.Client.Credential })
            .ToDictionaryAsync(row => row.Id, ct).ConfigureAwait(false);
        var store = services.GetRequiredService<FederationStore>();
        var identity = await store.GetSigningIdentityAsync(ct).ConfigureAwait(false);
        var signingKey = FederationSignatures.PublicKey(identity);
        return [.. rows.Select(row =>
        {
            if (!bindings.TryGetValue(row.Id, out var binding) || binding.ClientId != row.ClientId || binding.InterfaceId != row.InterfaceId
                || binding.SubscriptionId != row.SubscriptionId)
            {
                return row;
            }

            var subscription = LinkedProfileAccess.Subscription(identity.ServerId, row.SubscriptionId);
            var credential = SubscriptionAnswer.ConfigRevision(binding.Credential);
            var links = row.Links.Select(link =>
            {
                var fingerprint = Fingerprint(link);
                var ticket = new XrayHelloTicket(Purpose, address, signingKey, row.InterfaceId, row.Id,
                    fingerprint, subscription, credential);
                return Append(link, identity, ticket);
            }).ToArray();
            return row with { Links = links };
        })];
    }

    internal static string Fingerprint(string link)
    {
        var fragment = link.IndexOf('#', StringComparison.Ordinal);
        var body = fragment < 0 ? link : link[..fragment];
        return SubscriptionAnswer.ConfigRevision(body);
    }

    internal static string Append(string link, FederationSigningIdentity identity, XrayHelloTicket ticket)
    {
        var signed = FederationSignatures.SignDocument(identity, ticket);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(signed, FederationProtocol.Json);
        var encoded = Base64Url.EncodeToString(bytes);
        if (signed.Payload.Length > Base64Url.GetEncodedLength(MaxTicketBytes) || encoded.Length > MaxEncodedLength)
        {
            throw new XrayFailure("xray-advanced");
        }

        if (link.StartsWith("vmess://", StringComparison.Ordinal))
        {
            return XrayProfileLink.WithHello(link, encoded) ?? throw new XrayFailure("xray-advanced");
        }
        return QueryHelpers.AddQueryString(link, Parameter, encoded);
    }

    internal static (string Link, string? Ticket) Split(string link)
    {
        if (link.StartsWith("vmess://", StringComparison.Ordinal))
        {
            var address = XrayProfileLink.Address(link);
            if (address is not null)
            {
                var values = QueryHelpers.ParseQuery(address.Query);
                if (values.TryGetValue(Parameter, out var ticket) && ticket.Count == 1
                    && XrayProfileLink.WithHello(link, null) is { } unsigned)
                {
                    return (unsigned, ticket.ToString());
                }
            }
            return (link, null);
        }
        var fragment = link.IndexOf('#', StringComparison.Ordinal);
        var bare = fragment < 0 ? link : link[..fragment];
        var query = bare.IndexOf('?', StringComparison.Ordinal);
        if (query < 0)
        {
            return (link, null);
        }

        const string parameter = Parameter + "=";
        var separator = bare.LastIndexOf('&');
        var at = Math.Max(query, separator);
        var last = bare.AsSpan(at + 1);
        if (!last.StartsWith(parameter, StringComparison.Ordinal))
        {
            return (link, null);
        }

        var encoded = last[parameter.Length..];
        if (encoded.Length is 0 or > MaxEncodedLength || !Base64Url.IsValid(encoded))
        {
            return (link, null);
        }

        var original = fragment < 0 ? bare[..at] : bare[..at] + link[fragment..];
        return (original, encoded.ToString());
    }
}
