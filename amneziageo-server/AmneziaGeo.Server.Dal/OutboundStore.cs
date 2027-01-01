using System.Net;
using System.Text.Json;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Proxy;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Routing.Outbound;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// What managing an outbound produced.
/// </summary>
public enum OutboundOutcome
{
    Ok = 0,
    Invalid = 1,
    NameTaken = 2,
    Unknown = 3,
    NoMark = 4,
    AddressTaken = 5,
}

/// <summary>
/// The outbound a command produced, and why it was refused.
/// </summary>
public sealed record OutboundResult(OutboundOutcome Outcome, string Code, string Message, OutboundConfig? Record, TunnelAddressConflict? AddressConflict = null)
{
    /// <summary>
    /// Tells whether the command went through.
    /// </summary>
    public bool IsOk => Outcome == OutboundOutcome.Ok;

    /// <summary>
    /// Returns the outbound a command produced.
    /// </summary>
    public static OutboundResult Done(OutboundConfig outbound) =>
        new(OutboundOutcome.Ok, string.Empty, string.Empty, outbound);

    /// <summary>
    /// Returns a refusal with the reason behind it.
    /// </summary>
    public static OutboundResult No(OutboundOutcome outcome, string code, string message) =>
        new(outcome, code, message, null);
}

/// <summary>
/// Adds, changes and removes the outbounds the panel holds.
/// </summary>
public sealed class OutboundStore
{
    private static readonly char[] Breaks = [',', ' ', '\t', '\n', '\r'];
    private static readonly JsonSerializerOptions DiscoveryJson = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;

    private readonly TimeProvider _time;

    /// <summary>
    /// ctor
    /// </summary>
    public OutboundStore(AppDbContext db, TimeProvider? time = null)
    {
        _db = db;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Returns every outbound the panel holds, in the order they are read in.
    /// </summary>
    public async Task<IReadOnlyList<OutboundConfig>> ListAsync(CancellationToken ct)
    {
        var found = await _db.Outbounds
            .AsNoTracking()
            .OrderBy(outbound => outbound.Position)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var outbounds = await new LinkedPaths(_db).ResolveAsync([.. found.Select(Read)], ct).ConfigureAwait(false);
        outbounds = await AuthorizeXrayAsync(outbounds, ct).ConfigureAwait(false);
        if (outbounds.All(one => one.ProxyId is null))
        {
            return outbounds;
        }

        var proxies = new TransportProxyStore(_db);
        var ids = outbounds.Select(one => one.ProxyId).OfType<long>().Distinct().ToArray();
        var held = await _db.TransportProxies.AsNoTracking().Where(one => ids.Contains(one.Id)).ToListAsync(ct).ConfigureAwait(false);
        var targets = await proxies.TargetsAsync(held, ct).ConfigureAwait(false);
        var byId = held.ToDictionary(one => one.Id);
        return [.. outbounds.Select(one => one.ProxyId is { } proxyId && byId.TryGetValue(proxyId, out var proxy)
            ? one with { ProxyLink = Link(one, proxy, targets[proxyId]) }
            : one)];
    }

    /// <summary>
    /// Returns one outbound, or null when the panel holds none under the number.
    /// </summary>
    public async Task<OutboundConfig?> FindAsync(long id, CancellationToken ct)
    {
        var found = await _db.Outbounds
            .AsNoTracking()
            .FirstOrDefaultAsync(outbound => outbound.Id == id, ct)
            .ConfigureAwait(false);

        return found is null ? null : await ResolveAsync(Read(found), ct).ConfigureAwait(false);
    }

    public async Task<bool> DiscoverAsync(OutboundConfig held, OutboundDiscovery observed, CancellationToken ct)
    {
        var before = DiscoveryText(held.Discovery);
        var after = DiscoveryText(observed);
        var changed = await _db.Outbounds.Where(one => one.Id == held.Id && one.UpdatedUtc == held.UpdatedUtc
            && one.DiscoveryJson == before).ExecuteUpdateAsync(set => set.SetProperty(one => one.DiscoveryJson, after), ct).ConfigureAwait(false);
        return changed == 1;
    }

    private static string DiscoveryText(OutboundDiscovery discovery) => discovery is
        { Service: { Port: 0, ServerName.Length: 0, Pin.Length: 0 }, Active: null, CheckedUtc: null, Fault.Length: 0, Offers.Count: 0 }
        ? string.Empty : JsonSerializer.Serialize(discovery, DiscoveryJson);

    internal static OutboundDiscovery ReadDiscovery(string text) =>
        text.Length == 0 ? new() : JsonSerializer.Deserialize<OutboundDiscovery>(text, DiscoveryJson) ?? new();

    /// <summary>
    /// Adds the outbound that leaves through the uplink of the host, once, to a fresh database.
    /// </summary>
    public Task SeedAsync(CancellationToken ct) => _db.AloneAsync(() => AddDirectAsync(ct), ct);

    // Adds the outbound through the uplink of the host when the database holds no outbound.
    private async Task AddDirectAsync(CancellationToken ct)
    {
        if (await _db.Outbounds.AnyAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        var now = _time.GetUtcNow();
        var entity = new OutboundEntity { CreatedUtc = now, UpdatedUtc = now };
        Write(entity, OutboundDefaults.Direct());

        _db.Outbounds.Add(entity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds an outbound, giving it the first free mark and the place at the end.
    /// </summary>
    public Task<OutboundResult> AddAsync(OutboundConfig draft, CancellationToken ct) => _db.AloneAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (await TakenAsync(draft.Name, 0, ct).ConfigureAwait(false))
        {
            return Taken(draft.Name);
        }

        var mark = await FreeMarkAsync(ct).ConfigureAwait(false);
        if (mark == 0)
        {
            return OutboundResult.No(OutboundOutcome.NoMark, "no-mark", "the panel holds as many outbounds as it can");
        }

        var full = draft with
        {
            Mark = mark,
            Table = OutboundRules.TableOf(mark, draft.Kind),
            Position = await NextPositionAsync(ct).ConfigureAwait(false),
        };

        if (full.Kind == OutboundKind.Xray)
        {
            var number = mark - OutboundRules.FirstMark + 1;
            full = full with { Address = [$"169.254.{number}.1/32", $"fd42:a6:{number:x}::1/128"] };
        }

        full = await ResolveAsync(full, ct).ConfigureAwait(false);
        var fault = OutboundRules.Check(full) ?? await CheckConnectionAsync(full, ct).ConfigureAwait(false);
        if (fault is not null)
        {
            return Refused(fault);
        }

        if (await TunnelAddressConflicts.OutboundAsync(_db, full, null, ct).ConfigureAwait(false) is { } conflict)
        {
            return Conflict(conflict);
        }

        var now = _time.GetUtcNow();
        var entity = new OutboundEntity { CreatedUtc = now, UpdatedUtc = now };
        Write(entity, full);
        _db.Outbounds.Add(entity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return OutboundResult.Done(Read(entity) with { ProxyLink = full.ProxyLink });
    }, ct);

    /// <summary>
    /// Replaces the settings of an outbound, keeping its mark and its place and carrying a new name into what names it.
    /// </summary>
    public Task<OutboundResult> ChangeAsync(long id, OutboundConfig draft, CancellationToken ct) => _db.AloneAsync(async () =>
    {
        ArgumentNullException.ThrowIfNull(draft);

        var entity = await _db.Outbounds.FirstOrDefaultAsync(outbound => outbound.Id == id, ct).ConfigureAwait(false);
        if (entity is null)
        {
            return Missing(id);
        }

        if (entity.Kind != draft.Kind && (draft.Kind == OutboundKind.Xray || entity.Kind == OutboundKind.Xray))
        {
            return OutboundResult.No(OutboundOutcome.Invalid, "xray-outbound-kind", "choose a separate connection for this transport");
        }

        if (await TakenAsync(draft.Name, id, ct).ConfigureAwait(false))
        {
            return Taken(draft.Name);
        }

        var mark = (uint)entity.Mark;
        var full = await ResolveAsync(draft with
        {
            Id = id, ParentId = entity.ParentId, Mark = mark, Position = entity.Position, Table = OutboundRules.TableOf(mark, draft.Kind),
            Address = entity.Kind == OutboundKind.Xray ? Parts(entity.Address) : draft.Address,
        }, ct).ConfigureAwait(false);
        var fault = OutboundRules.Check(full) ?? await CheckConnectionAsync(full, ct).ConfigureAwait(false);
        if (fault is not null)
        {
            return Refused(fault);
        }

        if (await TunnelAddressConflicts.OutboundAsync(_db, full, Read(entity), ct).ConfigureAwait(false) is { } conflict)
        {
            return Conflict(conflict);
        }

        var old = entity.Name;
        var now = _time.GetUtcNow();
        Write(entity, full);
        entity.UpdatedUtc = now;
        await NameFollow.WayAsync(_db, old, entity.Name, now, ct).ConfigureAwait(false);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        return OutboundResult.Done(Read(entity) with { ProxyLink = full.ProxyLink });
    }, ct);

    /// <summary>
    /// Turns an outbound on or off.
    /// </summary>
    public Task<OutboundResult> SwitchAsync(long id, bool on, CancellationToken ct) => _db.AloneAsync(async () =>
    {
        var entity = await _db.Outbounds.FirstOrDefaultAsync(outbound => outbound.Id == id, ct).ConfigureAwait(false);
        if (entity is null)
        {
            return Missing(id);
        }

        var held = Read(entity);
        if (await TunnelAddressConflicts.OutboundAsync(_db, held with { IsEnabled = on }, held, ct).ConfigureAwait(false) is { } conflict)
        {
            return Conflict(conflict);
        }

        entity.IsEnabled = on;
        entity.UpdatedUtc = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        return OutboundResult.Done(await ResolveAsync(Read(entity), ct).ConfigureAwait(false));
    }, ct);

    /// <summary>
    /// Removes an unused linked server.
    /// </summary>
    public Task<OutboundResult> RemoveAsync(long id, CancellationToken ct) => _db.AloneAsync(async () =>
    {
        var entity = await _db.Outbounds.FirstOrDefaultAsync(outbound => outbound.Id == id, ct).ConfigureAwait(false);
        if (entity is null)
        {
            return Missing(id);
        }

        if (await _db.Outbounds.AnyAsync(one => one.ParentId == id, ct).ConfigureAwait(false))
        {
            return OutboundResult.No(OutboundOutcome.Invalid, "outbound-has-connections", "the linked server has additional connections");
        }

        if (await UserAsync(entity.Name, ct).ConfigureAwait(false) is { } user)
        {
            return OutboundResult.No(OutboundOutcome.Invalid, "outbound-in-use", user);
        }

        var gone = Read(entity);
        _db.Outbounds.Remove(entity);
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);

        return OutboundResult.Done(gone);
    }, ct);

    /// <summary>
    /// Swaps an outbound with the one above or below it.
    /// </summary>
    public Task<OutboundResult> MoveAsync(long id, bool up, CancellationToken ct, long? targetId = null) => _db.AloneAsync(async () =>
    {
        var all = await _db.Outbounds
            .Where(one => targetId == null || one.Kind != OutboundKind.Local && one.ParentId == null)
            .OrderBy(one => one.Position).ThenBy(one => one.Id).ToListAsync(ct).ConfigureAwait(false);
        var index = all.FindIndex(one => one.Id == id);
        if (index < 0)
        {
            return Missing(id);
        }

        var outbound = all[index];
        var target = targetId.HasValue ? all.FindIndex(one => one.Id == targetId.Value) : index + (up ? -1 : 1);
        if (targetId.HasValue && target < 0)
        {
            return Missing(targetId.Value);
        }

        var next = targetId.HasValue ? RowOrder.Destination(index, target, up) : target;
        if (next >= 0 && next < all.Count && next != index)
        {
            RowOrder.Place(all, index, next, one => one.Position, (one, position) => one.Position = position);
            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        return OutboundResult.Done(await ResolveAsync(Read(outbound), ct).ConfigureAwait(false));
    }, ct);

    private async Task<OutboundConfig> ResolveAsync(OutboundConfig outbound, CancellationToken ct)
    {
        outbound = (await new LinkedPaths(_db).ResolveAsync([outbound], ct).ConfigureAwait(false))[0];
        outbound = (await AuthorizeXrayAsync([outbound], ct).ConfigureAwait(false))[0];
        if (outbound.ProxyId is not { } id)
        {
            return outbound;
        }

        var catalog = new TransportProxyStore(_db);
        var proxy = await catalog.FindAsync(id, ct).ConfigureAwait(false);
        var link = proxy is null ? null : Link(outbound, proxy, await catalog.TargetsAsync(proxy, ct).ConfigureAwait(false));
        return outbound with { ProxyLink = link };
    }

    private async Task<IReadOnlyList<OutboundConfig>> AuthorizeXrayAsync(IReadOnlyList<OutboundConfig> outbounds, CancellationToken ct)
    {
        if (!outbounds.Any(item => item.Kind == OutboundKind.Xray && item.XrayPeer is not null))
        {
            return outbounds;
        }

        var store = new FederationStore(_db, _time);
        var peers = await store.ListExchangeAsync(ct).ConfigureAwait(false);
        var eligible = peers.Where(peer => peer is { Credentials: not null } && peer.Error != "unauthorized"
            && peer.Policy.Roles.Any(role => role.Role == "amnezia" && role.ReceiveCatalog))
            .ToDictionary(peer => peer.Peer.Id, peer => peer.Credentials!.LinkId);
        return [.. outbounds.Select(item => item.Kind == OutboundKind.Xray && item.XrayPeer is { } id
            ? item with { XrayAllowed = eligible.TryGetValue(id, out var link) && item.XrayPeerLink == link } : item)];
    }

    private static OutboundProxyLink? Link(OutboundConfig outbound, TransportProxyEntity proxy, ProxyTargets? targets)
    {
        var anonymous = ProxyTargetRules.AllowsAnonymous(targets, outbound.Host, outbound.Port, proxy.AllowAnonymous);
        if (!TransportProxyStore.AllowsOutbound(proxy, targets, outbound.Host, outbound.Port)
            || (!anonymous && outbound.ProxyToken.Length == 0)
            || !ProxyTargetRules.TryHost(proxy.Host, out var host))
        {
            return null;
        }

        var endpoint = new UriBuilder("wss", host, proxy.Port, proxy.Path.Trim('/'));
        return new OutboundProxyLink(endpoint.Uri.AbsoluteUri, proxy.ServerName, proxy.Pin);
    }

    private async Task<OutboundFault?> CheckConnectionAsync(OutboundConfig outbound, CancellationToken ct)
    {
        var root = outbound.ParentId ?? outbound.Id;
        if (outbound.ParentId is { } parent && !await _db.Outbounds.AnyAsync(
            one => one.Id == parent && one.ParentId == null && one.Kind != OutboundKind.Local, ct).ConfigureAwait(false))
        {
            return new OutboundFault("unknown-linked-server", "the linked server does not exist");
        }

        if (root <= 0)
        {
            return null;
        }

        var others = await _db.Outbounds.AsNoTracking()
            .Where(one => one.Id != outbound.Id && (one.Id == root || one.ParentId == root))
            .ToListAsync(ct).ConfigureAwait(false);
        if (others.Count == 0)
        {
            return null;
        }

        if (!OutboundKind.HasLink(outbound.Kind))
        {
            return new OutboundFault("bad-outbound-connection", "a linked server with connections requires a tunnel");
        }

        var peer = OutboundKind.HasAwg(outbound.Kind) ? Curve25519.PublicOf(outbound.PrivateKey) : null;
        var addresses = outbound.Address.Select(InterfaceAddress).ToHashSet();
        if (others.Any(one => peer is not null && one.PublicKey == peer
            || Parts(one.Address).Select(InterfaceAddress).Any(addresses.Contains)))
        {
            return new OutboundFault("outbound-peer-in-use", "connections to a linked server require distinct peer keys and addresses");
        }

        return null;
    }

    private static IPAddress? InterfaceAddress(string range) =>
        IPAddress.TryParse(range.Split('/')[0].Trim(), out var address) ? address : null;

    private static OutboundResult Conflict(TunnelAddressConflict conflict) =>
        new(OutboundOutcome.AddressTaken, TunnelAddressConflict.Error, conflict.Describe(), null, conflict);

    private static OutboundResult Refused(OutboundFault fault) =>
        OutboundResult.No(OutboundOutcome.Invalid, fault.Code, fault.Message);

    private async Task<string?> UserAsync(string name, CancellationToken ct)
    {
        if (await _db.Rules.AnyAsync(rule => rule.Outbound == name, ct).ConfigureAwait(false))
        {
            return $"a rule leaves through the outbound '{name}'";
        }

        var balancers = await _db.Balancers.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);
        var balancer = balancers.FirstOrDefault(one => NameFollow.Names(one.Members, name, StringComparer.Ordinal));
        if (balancer is not null)
        {
            return $"the balancer '{balancer.Name}' picks from the outbound '{name}'";
        }

        return null;
    }

    private async Task<bool> TakenAsync(string name, long id, CancellationToken ct)
    {
        var body = name.Trim();
        if (await _db.Outbounds.AnyAsync(one => one.Name == body && one.Id != id, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (await _db.Balancers.AnyAsync(one => one.Name == body, ct).ConfigureAwait(false))
        {
            return true;
        }
        var unchanged = id > 0 && await _db.Outbounds.AnyAsync(one => one.Id == id && one.Name == body, ct).ConfigureAwait(false);
        return !unchanged && await _db.Configs.AnyAsync(one => one.Name == body, ct).ConfigureAwait(false);
    }

    private async Task<uint> FreeMarkAsync(CancellationToken ct)
    {
        var taken = await _db.Outbounds.Select(outbound => outbound.Mark).ToListAsync(ct).ConfigureAwait(false);
        for (var mark = OutboundRules.FirstMark; mark <= OutboundRules.LastMark; mark++)
        {
            if (!taken.Contains(mark))
            {
                return mark;
            }
        }

        return 0;
    }

    private async Task<int> NextPositionAsync(CancellationToken ct)
    {
        var last = await _db.Outbounds.MaxAsync(outbound => (int?)outbound.Position, ct).ConfigureAwait(false);

        return (last ?? 0) + 1;
    }

    private static OutboundResult Missing(long id) =>
        OutboundResult.No(OutboundOutcome.Unknown, "unknown-outbound", $"there is no outbound under the number {id}");

    private static OutboundResult Taken(string name) =>
        OutboundResult.No(
            OutboundOutcome.NameTaken,
            "name-taken",
            $"the panel already carries an outbound called '{name}'");

    private static OutboundConfig Read(OutboundEntity entity) => new()
    {
        Id = entity.Id,
        ParentId = entity.ParentId,
        XrayPeer = entity.XrayPeer,
        XrayPeerLink = entity.XrayPeerLink,
        XrayCredential = entity.XrayCredential,
        ProxyId = entity.ProxyId,
        ProxyToken = entity.ProxyToken,
        Discovery = ReadDiscovery(entity.DiscoveryJson),
        Name = entity.Name,
        Kind = entity.Kind,
        Position = entity.Position,
        IsEnabled = entity.IsEnabled,
        Host = entity.Host,
        Port = entity.Port,
        Proxy = entity.Proxy,
        PrivateKey = entity.PrivateKey,
        PublicKey = entity.PublicKey,
        PeerKey = entity.PeerKey,
        PresharedKey = entity.PresharedKey,
        Address = Parts(entity.Address),
        Mtu = entity.Mtu,
        Keepalive = entity.Keepalive,
        Probe = entity.Probe,
        ProbeEvery = entity.ProbeEvery,
        ClosePrivate = entity.ClosePrivate,
        Mark = (uint)entity.Mark,
        Table = entity.Table,
        Dns = Parts(entity.Dns),
        CreatedUtc = entity.CreatedUtc,
        UpdatedUtc = entity.UpdatedUtc,
        CpsProfile = entity.CpsProfile,
        Obfuscation = new ObfuscationSettings
        {
            Jc = entity.Jc,
            Jmin = entity.Jmin,
            Jmax = entity.Jmax,
            S1 = entity.S1,
            S2 = entity.S2,
            S3 = entity.S3,
            S4 = entity.S4,
            H1 = entity.H1,
            H2 = entity.H2,
            H3 = entity.H3,
            H4 = entity.H4,
            I1 = entity.I1,
            I2 = entity.I2,
            I3 = entity.I3,
            I4 = entity.I4,
            I5 = entity.I5,
            HeaderProtectionKey = entity.HeaderProtectionKey,
            ContentPaddingAddition = entity.ContentPaddingAddition,
            RekeyAfterTime = entity.RekeyAfterTime,
            RekeyTimeout = entity.RekeyTimeout,
            RejectAfterTime = entity.RejectAfterTime,
            KeepaliveTimeout = entity.KeepaliveTimeout,
            MaxHandshakeAttempts = entity.MaxHandshakeAttempts,
            RandomTrailers = entity.RandomTrailers,
            DisableCookies = entity.DisableCookies,
        },
    };

    private static void Write(OutboundEntity entity, OutboundConfig outbound)
    {
        entity.Dns = string.Join(", ", outbound.Dns);
        entity.Name = outbound.Name;
        entity.Kind = outbound.Kind;
        entity.Position = outbound.Position;
        entity.IsEnabled = outbound.IsEnabled;
        entity.Host = outbound.Host.Trim();
        entity.Port = outbound.Port;
        entity.ParentId = outbound.ParentId;
        entity.XrayPeer = outbound.XrayPeer;
        entity.XrayPeerLink = outbound.XrayPeerLink;
        entity.XrayCredential = outbound.XrayCredential;
        entity.ProxyId = outbound.ProxyId;
        entity.ProxyToken = outbound.ProxyToken;
        entity.DiscoveryJson = DiscoveryText(outbound.Discovery);
        entity.Proxy = outbound.Proxy.Trim();
        entity.PrivateKey = outbound.PrivateKey;
        entity.PublicKey = outbound.PrivateKey.Length > 0 ? Curve25519.PublicOf(outbound.PrivateKey) : string.Empty;
        entity.PeerKey = outbound.PeerKey.Trim();
        entity.PresharedKey = outbound.PresharedKey.Trim();
        entity.Address = string.Join(", ", outbound.Address);
        entity.Mtu = outbound.Mtu;
        entity.Keepalive = outbound.Keepalive;
        entity.Probe = outbound.Probe.Trim();
        entity.ProbeEvery = outbound.ProbeEvery;
        entity.ClosePrivate = outbound.ClosePrivate;
        entity.Mark = outbound.Mark;
        entity.Table = outbound.Table;
        entity.Jc = outbound.Obfuscation.Jc;
        entity.Jmin = outbound.Obfuscation.Jmin;
        entity.Jmax = outbound.Obfuscation.Jmax;
        entity.S1 = outbound.Obfuscation.S1;
        entity.S2 = outbound.Obfuscation.S2;
        entity.S3 = outbound.Obfuscation.S3;
        entity.S4 = outbound.Obfuscation.S4;
        entity.H1 = outbound.Obfuscation.H1;
        entity.H2 = outbound.Obfuscation.H2;
        entity.H3 = outbound.Obfuscation.H3;
        entity.H4 = outbound.Obfuscation.H4;
        entity.I1 = Text(outbound.Obfuscation.I1);
        entity.I2 = Text(outbound.Obfuscation.I2);
        entity.I3 = Text(outbound.Obfuscation.I3);
        entity.I4 = Text(outbound.Obfuscation.I4);
        entity.I5 = Text(outbound.Obfuscation.I5);
        entity.CpsProfile = outbound.CpsProfile;
        entity.HeaderProtectionKey = outbound.Obfuscation.HeaderProtectionKey.Trim();
        entity.ContentPaddingAddition = outbound.Obfuscation.ContentPaddingAddition.Trim();
        entity.RekeyAfterTime = outbound.Obfuscation.RekeyAfterTime.Trim();
        entity.RekeyTimeout = outbound.Obfuscation.RekeyTimeout.Trim();
        entity.RejectAfterTime = outbound.Obfuscation.RejectAfterTime.Trim();
        entity.KeepaliveTimeout = outbound.Obfuscation.KeepaliveTimeout.Trim();
        entity.MaxHandshakeAttempts = outbound.Obfuscation.MaxHandshakeAttempts.Trim();
        entity.RandomTrailers = outbound.Obfuscation.RandomTrailers;
        entity.DisableCookies = outbound.Obfuscation.DisableCookies;
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<string> Parts(string text) =>
        [.. text.Split(Breaks, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
