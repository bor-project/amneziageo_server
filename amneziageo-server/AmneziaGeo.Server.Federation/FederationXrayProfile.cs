using System.Text.Json.Serialization;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.WebUtilities;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationXrayProfile(Guid Id, string Name, string[] Links, DateTimeOffset? ExpiresAt)
{
    internal static FederationXrayProfile FromMember(XraySubscriptionMember member)
    {
        var links = member.Links.ToArray();
        return new FederationXrayProfile(member.Id, member.Name, links, member.ExpiresAt);
    }

    internal bool Valid() => Id != Guid.Empty && Name is { Length: > 0 and <= 256 }
        && !string.IsNullOrWhiteSpace(Name) && !Name.Any(char.IsControl)
        && Links is { Length: > 0 and <= 64 } && Links.All(FederationXrayAddress.ValidLink)
        && Links.Distinct(StringComparer.Ordinal).Count() == Links.Length;

    internal bool Active(DateTimeOffset now) => ExpiresAt is null || ExpiresAt > now;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationPublicXrayProfile(Guid Id, FederationXrayAddress[] Addresses, DateTimeOffset? ExpiresAt)
{
    internal static FederationPublicXrayProfile? FromProfile(FederationXrayProfile profile)
    {
        var addresses = profile.Links.Select(FederationXrayAddress.FromLink).OfType<FederationXrayAddress>()
            .Distinct().ToArray();
        return addresses.Length == 0 ? null : new FederationPublicXrayProfile(profile.Id, addresses, profile.ExpiresAt);
    }

    internal bool Valid() => Id != Guid.Empty && Addresses is { Length: > 0 and <= 64 }
        && Addresses.All(item => item is not null && item.Valid())
        && Addresses.Distinct().Count() == Addresses.Length;

    internal bool Active(DateTimeOffset now) => ExpiresAt is null || ExpiresAt > now;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record FederationXrayAddress(string Host, int Port, string Transport, string Security)
{
    internal static FederationXrayAddress? FromLink(string link)
    {
        var address = XraySubscriptionMember.VlessAddress(link);
        if (address is null)
        {
            return null;
        }

        var host = FederationCatalogContract.Host(address.IdnHost.Trim('[', ']'));
        if (host is null)
        {
            return null;
        }

        var query = QueryHelpers.ParseQuery(address.Query);
        var transport = query.TryGetValue("type", out var type) ? type.ToString() : "tcp";
        var security = query.TryGetValue("security", out var mode) ? mode.ToString() : "none";
        var result = new FederationXrayAddress(host, address.Port, transport, security);
        return result.Valid() ? result : null;
    }

    internal static bool ValidLink(string link) => XraySubscriptionMember.VlessAddress(link) is not null;

    internal bool Valid() => FederationCatalogContract.Host(Host) is { } host && host == Host
        && FederationCatalogContract.Port(Port)
        && Transport is "tcp" or "raw" or "xhttp" or "ws" or "grpc" or "httpupgrade" or "kcp" or "quic"
        && Security is "none" or "tls" or "reality";
}
