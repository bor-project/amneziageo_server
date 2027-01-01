using System.Text.Json;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Awg.Client;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Federation;

internal static class FederationXrayReplica
{
    internal static FederationReplicaDocument? WithProfiles(
        FederationReplicaDocument document,
        IReadOnlyList<XraySubscriptionMember> members,
        bool publicOnly,
        DateTimeOffset? expiresAt = null,
        IReadOnlyList<string>? order = null)
    {
        var profiles = members.Select(FederationXrayProfile.FromMember).ToArray();
        if (!profiles.All(profile => profile.Valid()))
        {
            throw new InvalidDataException("A federated Xray member is invalid.");
        }

        var publicProfiles = publicOnly
            ? profiles.Select(FederationPublicXrayProfile.FromProfile).OfType<FederationPublicXrayProfile>().ToArray() : [];
        var result = document with
        {
            Xray = !publicOnly && profiles.Length > 0 ? profiles : null,
            PublicXray = publicProfiles.Length > 0 ? publicProfiles : null,
            ExpiresAt = expiresAt,
        };
        if (result.Body is null && result.PublicProfiles is null && result.Xray is null && result.PublicXray is null)
        {
            return null;
        }

        if (order is not null)
        {
            var ids = MemberIds(result).ToHashSet(StringComparer.Ordinal);
            result = result with { Order = [.. order.Where(ids.Contains)] };
        }

        if (result.IsXrayFormat && !Valid(result))
        {
            throw new InvalidDataException("A federated Xray configuration exceeds the export limit or has invalid members.");
        }

        return result;
    }

    internal static FederationReplicaDocument WithRouting(
        FederationReplicaDocument document,
        MixedRoutingSnapshot? routing)
    {
        if (routing is null || document.IsPublic || document.Role is not null)
        {
            return document;
        }

        var members = MemberIds(document);
        var selected = routing.For(members);
        if (selected is null)
        {
            return document;
        }

        var enriched = document with { Routing = selected };
        return Valid(enriched) ? enriched : document;
    }

    internal static bool Valid(FederationReplicaDocument document)
    {
        if (document.Role is not (null or "amnezia"))
        {
            return false;
        }

        var valid = document.IsPublic ? ValidPublic(document) : ValidFull(document);
        if (!valid)
        {
            return false;
        }

        var ids = MemberIds(document).ToArray();
        if (ids.Length is < 1 or > FederationStore.MaxReplicaMembers
            || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length
            || document.Routing is { } routing
                && (document.IsPublic || document.Role is not null || !routing.IsValidFor(ids))
            || document.Order is { } order
            && (order.Length != ids.Length || !ids.ToHashSet(StringComparer.Ordinal).SetEquals(order)))
        {
            return false;
        }

        var plain = document with { TransportProofs = null };
        return JsonSerializer.SerializeToUtf8Bytes(plain, FederationProtocol.Json).Length <= FederationReplicaSync.MaxDocumentBytes;
    }

    internal static SubscriptionSet Set(FederationReplicaDocument document, DateTimeOffset now)
    {
        var links = FederationReplicaFormat.Links(document.Body, document.MemberIds, includeNames: true, out var names);
        var ids = document.MemberIds ?? [];
        var awg = links is not null && names is not null ? AwgSet(links, names, ids) : null;
        var xray = document.Xray?.Where(profile => profile.Active(now))
            .Select(profile => new XraySubscriptionMember(profile.Id, profile.Name, profile.Links, profile.ExpiresAt)).ToArray();
        var feed = xray is { Length: > 0 } ? new XraySubscription(xray) : null;
        var set = new SubscriptionSet(awg, feed, document.Order);
        if (document.Routing is null)
        {
            return set;
        }

        var active = ids.Select(ConfigItems.Id).Concat((xray ?? []).Select(profile => $"xray-{profile.Id:D}"));
        return set with { Routing = document.Routing.For(active) };
    }

    private static ClientFeed AwgSet(string[] links, string?[] names, long[] ids)
    {
        var sheets = new List<ClientSheet>(ids.Length);
        for (var index = 0; index < ids.Length; index++)
        {
            var id = ids[index];
            var name = names[index] is { Length: > 0 } title ? title : ConfigItems.Id(id);
            sheets.Add(new ClientSheet(name, "", "", "", "", links[index], MemberId: id));
        }

        return new ClientFeed(links, 0, 0, 0) { Sheets = sheets };
    }

    private static bool ValidPublic(FederationReplicaDocument document) =>
        document is { Body: null, MemberIds: null, Xray: null }
        && (document.PublicProfiles is null || FederationReplicaSync.ValidPublicDocument(document))
        && (document.PublicXray is null || document.PublicXray is { Length: > 0 and <= FederationStore.MaxReplicaMembers } profiles
            && profiles.All(profile => profile is not null && profile.Valid()));

    private static bool ValidFull(FederationReplicaDocument document) =>
        document.TransportProofs is null
        && (document.Body is null ? document.MemberIds is null
            : document.MemberIds is not null && FederationReplicaFormat.Links(document.Body, document.MemberIds) is not null)
        && (document.Xray is null || document.Xray is { Length: > 0 and <= FederationStore.MaxReplicaMembers } profiles
            && profiles.All(profile => profile is not null && profile.Valid()));

    private static IEnumerable<string> MemberIds(FederationReplicaDocument document)
    {
        var awg = document.PublicProfiles?.Select(profile => profile.MemberId) ?? document.MemberIds ?? [];
        var xray = document.PublicXray?.Select(profile => profile.Id) ?? document.Xray?.Select(profile => profile.Id) ?? [];
        return awg.Select(ConfigItems.Id).Concat(xray.Select(id => "xray-" + id.ToString("D")));
    }
}
