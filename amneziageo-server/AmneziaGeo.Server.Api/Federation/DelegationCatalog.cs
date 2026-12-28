using System.Collections.Concurrent;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record DelegationSnapshot(
    string Link,
    bool Online,
    IReadOnlyDictionary<AccessInterface, DelegatedInterface> Entries);

internal sealed class DelegationCatalog
{
    private readonly ConcurrentDictionary<Guid, DelegationSnapshot> _nodes = new();
    private readonly IPersonalComposition _composition;

    /// <summary>
    /// ctor
    /// </summary>
    public DelegationCatalog(IPersonalComposition composition)
    {
        _composition = composition;
    }

    internal DelegationSnapshot? Store(FederationExchangeState peer, DelegationReply? reply)
    {
        var server = peer.Peer.Id;
        if (!InterfaceGrants.Consumes(peer) || peer.Credentials is not { } link)
        {
            _nodes.TryRemove(server, out _);
            return null;
        }

        if (reply is not { Status: "ok", Interfaces: { Length: <= 512 } entries })
        {
            Offline(server);
            return null;
        }

        var targets = new Dictionary<AccessInterface, DelegatedInterface>();
        foreach (var item in entries)
        {
            if (item is null || item.Grant == Guid.Empty || !Label(item.Name) || !Label(item.Transport))
            {
                Offline(server);
                return null;
            }

            var key = new PanelTarget(server, item.Protocol, item.InterfaceId);
            var target = key.Target();
            if (!targets.TryAdd(target, item))
            {
                Offline(server);
                return null;
            }
        }

        var selection = targets.Keys.Select(target => new InterfaceSelection(target, null)).ToArray();
        _composition.ValidateTemplate(selection);
        var snapshot = new DelegationSnapshot(link.LinkId, true, targets);
        _nodes[server] = snapshot;
        return snapshot;
    }

    internal void Offline(Guid server)
    {
        if (_nodes.TryGetValue(server, out var previous))
        {
            var next = previous with { Online = false };
            _nodes.TryUpdate(server, next, previous);
        }
    }

    internal void Append(
        FederationExchangeState peer,
        List<PanelInterface> entries,
        HashSet<Guid> offline)
    {
        var id = peer.Peer.Id;
        if (!InterfaceGrants.Consumes(peer) || !_nodes.TryGetValue(id, out var node)
            || peer.Credentials?.LinkId != node.Link || FederationProtocol.Address(peer.Peer.HttpsAddress) is not { } address)
        {
            return;
        }

        if (node.Online)
        {
            offline.Remove(id);
        }
        else
        {
            offline.Add(id);
        }

        foreach (var item in node.Entries.Values)
        {
            var available = node.Online && item.Available;
            var endpoint = new PanelInterface(
                id,
                address.Authority,
                item.Protocol,
                item.InterfaceId,
                item.Name,
                item.Transport,
                available,
                false);
            entries.Add(endpoint);
        }
    }

    private static bool Label(string? value) => value is { Length: <= 512 } && !value.Any(char.IsControl);
}
