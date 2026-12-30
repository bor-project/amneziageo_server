using System.Text.Json;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayClientCommitter
{
    Task<XrayChange<XrayClient>> CommitBindingAsync(
        XrayClientCreate request,
        bool attach,
        Action<AppDbContext> stage,
        CancellationToken ct);
}

internal sealed class NativeXrayClients : IXrayClients, IXrayClientPolicyWriter, IXraySubscriptionPolicy, IXrayClientCommitter
{
    private readonly NativeXrayRuntime _runtime;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXrayClients(NativeXrayRuntime runtime)
    {
        _runtime = runtime;
    }

    public async Task<IReadOnlyList<XrayClient>> ListClientsAsync(int inboundId, CancellationToken ct)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        if (!state.Inbounds.Any(item => item.Id == inboundId))
        {
            throw new XrayFailure("xray-inbound-missing");
        }

        return [.. Members(state, inboundId).Select(View)];
    }

    public Task<XrayChange<XrayClient>> EnsureVlessClientAsync(XrayClientCreate request, CancellationToken ct) =>
        _runtime.ChangeAsync(state => Bind(state, request, attach: true), ct);

    public Task<XrayChange<XrayClient>> DetachVlessClientAsync(XrayClientCreate request, CancellationToken ct) =>
        _runtime.ChangeAsync(state => Bind(state, request, attach: false), ct);

    public Task<XrayChange<XrayClient>> CommitBindingAsync(
        XrayClientCreate request,
        bool attach,
        Action<AppDbContext> stage,
        CancellationToken ct) =>
        _runtime.ChangeAsync(state => Bind(state, request, attach), ct, stage: (db, _) => stage(db));

    public Task<XrayChange<XrayClient>> SetPolicyAsync(
        XrayClientIdentity identity,
        XrayClientPolicy policy,
        IReadOnlyDictionary<int, string> inbounds,
        string? expectedRevision,
        CancellationToken ct) =>
        _runtime.ChangeAsync(state => SetPolicy(state, identity, policy, inbounds, expectedRevision), ct);

    public async Task<XraySubscriptionAccess> ReadAccessAsync(
        XrayClientIdentity identity,
        string? device,
        CancellationToken ct,
        bool preview = false)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        var access = Access(state, identity, device, register: false, preview);
        if (access is { Allowed: false })
        {
            return access;
        }
        if (_runtime.CoreState != "running")
        {
            throw new XrayFailure("xray-routing-core");
        }
        if (access is not null)
        {
            return access;
        }

        var result = await _runtime.ChangeAsync(Register, ct).ConfigureAwait(false);
        return result.Value ?? throw new XrayFailure(result.Code ?? "xray-settings");

        XrayChange<XraySubscriptionAccess> Register(NativeXrayState current)
        {
            var decision = Access(current, identity, device, register: true)!;
            var outcome = decision.Allowed ? XrayChangeState.Recorded : XrayChangeState.Conflict;
            return new XrayChange<XraySubscriptionAccess>(outcome, decision);
        }
    }

    internal static XraySubscriptionAccess? Access(
        NativeXrayState state,
        XrayClientIdentity identity,
        string? device,
        bool register,
        bool preview = false)
    {
        CheckPanel(state, identity.PanelId);
        var client = Find(state, identity.Email);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (client is null || client.Credential != identity.Credential || !IsActive(client, now)
            || !state.Inbounds.Any(inbound => inbound.Enabled && client.InboundIds.Contains(inbound.Id)))
        {
            return new XraySubscriptionAccess(false, null);
        }
        return NativeXrayAccess.Check(state, client, device, register, preview);
    }

    internal static bool IsActive(NativeXrayClient client, long now)
    {
        var enabled = client.BlockedUntil <= now;
        var traffic = new XrayClientTraffic(client.Upload, client.Download, enabled, client.BlockedUntil);
        return XrayClientState.Status(client.Policy, traffic, now) == "active";
    }

    internal static JsonElement Settings(NativeXrayState state, int inboundId)
    {
        var clients = Members(state, inboundId).Select(client => new
        {
            id = client.Credential,
            email = client.Email,
            enable = client.Policy.Enabled,
            expiryTime = client.Policy.ExpiryTime,
            totalGB = client.Policy.TrafficLimit,
            limitIp = client.Policy.IpLimit,
            group = client.Policy.Group,
            limitHwid = client.Policy.LimitHwid ?? 0,
            hostIds = client.Policy.HostIds,
        });
        var settings = new { decryption = "none", clients };
        return JsonSerializer.SerializeToElement(settings);
    }

    internal static JsonElement Data(NativeXrayState state, NativeXrayInbound inbound)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var clientStats = Members(state, inbound.Id).Select(client => new
        {
            email = client.Email,
            up = client.Upload,
            down = client.Download,
            enable = client.BlockedUntil <= now,
            blockedUntil = client.BlockedUntil,
        });
        var data = new
        {
            subSortIndex = inbound.Fields.SubSortIndex,
            excludeFromSubscription = inbound.Fields.ExcludeFromSubscription,
            clientStats,
        };
        return JsonSerializer.SerializeToElement(data);
    }

    internal static XrayChange<XrayClient> Bind(
        NativeXrayState state,
        XrayClientCreate request,
        bool attach)
    {
        CheckPanel(state, request.PanelId);
        if (request.OperationId == Guid.Empty || request.Credential == Guid.Empty || request.InboundId <= 0)
        {
            return Rejected("xray-client-request");
        }

        var inbound = state.Inbounds.SingleOrDefault(item => item.Id == request.InboundId);
        if (inbound is null)
        {
            if (attach || state.Inbounds.Any(item => item.Tag == request.InboundTag))
            {
                return Conflict();
            }
            return new XrayChange<XrayClient>(XrayChangeState.Recorded);
        }
        if (inbound.Tag != request.InboundTag)
        {
            return Conflict();
        }

        var email = request.ProviderEmail ?? "ag-" + request.OperationId.ToString("N");
        var client = Find(state, email);
        if (client is null)
        {
            if (!attach)
            {
                return new XrayChange<XrayClient>(XrayChangeState.Recorded);
            }
            if (request.AttachExisting || state.Clients.Any(item => item.Credential == request.Credential))
            {
                return Conflict();
            }
            var policy = new XrayClientPolicy(true, 0, 0, 0, string.Empty, 0);
            var memberships = new List<int> { inbound.Id };
            client = new NativeXrayClient(email, request.Credential, policy, memberships)
            {
                Bindings = request.PersonalBindingId.HasValue ? [] : null
            };
            state.Clients.Add(client);
        }
        else if (client.Credential != request.Credential
            || request.PersonalBindingId.HasValue != (client.Bindings is not null)
            || client.Bindings?.GetValueOrDefault(inbound.Id) is { } saved && saved.Id != request.PersonalBindingId)
        {
            return Conflict();
        }
        else if (!attach)
        {
            if (request.RemoveAccount && client.InboundIds.Any(id => id != inbound.Id))
            {
                return Conflict();
            }
            client.InboundIds.Remove(inbound.Id);
            client.Bindings?.Remove(inbound.Id);
            if (request.RemoveAccount)
            {
                state.Clients.Remove(client);
            }
        }
        else if (!client.InboundIds.Contains(inbound.Id))
        {
            client.InboundIds.Add(inbound.Id);
        }
        if (attach && request.PersonalBindingId is { } id && client.Bindings is { } bindings)
        {
            var link = new NativeXrayBinding(id);
            bindings.TryAdd(inbound.Id, link);
        }
        return Recorded(client);
    }

    internal static XrayChange<XrayClient> SetPolicy(
        NativeXrayState state,
        XrayClientIdentity identity,
        XrayClientPolicy policy,
        IReadOnlyDictionary<int, string> inbounds,
        string? expectedRevision = null)
    {
        CheckPanel(state, identity.PanelId);
        var client = Find(state, identity.Email);
        if (client is null || client.InboundIds.Count == 0)
        {
            return Rejected("xray-client-missing");
        }
        if (client.Credential != identity.Credential || client.InboundIds.Any(id =>
            !inbounds.TryGetValue(id, out var tag) || !state.Inbounds.Any(inbound => inbound.Id == id && inbound.Tag == tag)))
        {
            return Conflict();
        }

        if (expectedRevision is not null && XrayClientState.Revision(client.Policy) != expectedRevision)
        {
            return new XrayChange<XrayClient>(XrayChangeState.Conflict, Code: "xray-revision");
        }
        var updated = NativeXrayAccess.Apply(state, client, policy);
        if (updated is null)
        {
            return Rejected("xray-client-policy");
        }
        var index = state.Clients.IndexOf(client);
        state.Clients[index] = updated;
        return Recorded(updated);
    }

    private static void CheckPanel(NativeXrayState state, string? panelId)
    {
        if (panelId is not null && panelId != state.PanelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }
    }

    private static NativeXrayClient? Find(NativeXrayState state, string email) =>
        state.Clients.SingleOrDefault(client => string.Equals(client.Email, email, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<NativeXrayClient> Members(NativeXrayState state, int inboundId) =>
        state.Clients.Where(client => client.InboundIds.Contains(inboundId));

    private static XrayClient View(NativeXrayClient client) => new(client.Email, client.Policy.Enabled);

    private static XrayChange<XrayClient> Recorded(NativeXrayClient client)
    {
        var view = View(client);
        return new XrayChange<XrayClient>(XrayChangeState.Recorded, view);
    }

    private static XrayChange<XrayClient> Rejected(string code) => new(XrayChangeState.Rejected, Code: code);

    private static XrayChange<XrayClient> Conflict() => new(XrayChangeState.Conflict, Code: "xray-identity-conflict");
}
