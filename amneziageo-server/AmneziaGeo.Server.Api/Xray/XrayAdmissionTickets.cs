using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.Extensions.Caching.Memory;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayAdmissionTickets : IDisposable
{
    private readonly PanelSettings _panel;
    private readonly Lock _sync = new();
    private readonly MemoryCache _tickets;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayAdmissionTickets(PanelSettings panel)
    {
        _panel = panel;
        var options = new MemoryCacheOptions { SizeLimit = 8192 };
        _tickets = new MemoryCache(options);
    }

    internal string[] Add(
        string[] links,
        FederationSigningIdentity identity,
        string host,
        Guid node,
        Guid profile,
        string subscription,
        string credential)
    {
        var path = _panel.Prefix + XrayHelloLinks.Path[1..];
        var url = new UriBuilder(Uri.UriSchemeHttps, host, _panel.Port, path);
        var address = url.Uri.AbsoluteUri;
        var publicKey = FederationSignatures.PublicKey(identity);
        var subscriptionId = LinkedProfileAccess.Subscription(identity.ServerId, subscription);
        var stamp = SubscriptionAnswer.ConfigRevision(credential);
        var result = new string[links.Length];
        for (var index = 0; index < links.Length; index++)
        {
            var link = links[index];
            var fingerprint = XrayHelloLinks.Fingerprint(link);
            var ticket = new XrayHelloTicket(XrayHelloLinks.Purpose, address, publicKey, node, profile,
                fingerprint, subscriptionId, stamp);
            var key = (identity.ServerId, ticket, link);
            lock (_sync)
            {
                if (!_tickets.TryGetValue(key, out string? signed) || signed is null)
                {
                    signed = XrayHelloLinks.Append(link, identity, ticket);
                    var entry = new MemoryCacheEntryOptions { Size = 1 };
                    _tickets.Set(key, signed, entry);
                }
                result[index] = signed;
            }
        }
        return result;
    }

    internal static string PersonalScope(PersonalProfileEntity profile) =>
        $"personal/{profile.Id:D}/{profile.Generation}/{profile.BindingId}";

    public void Dispose()
    {
        _tickets.Dispose();
    }
}
