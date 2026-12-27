using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class XuiAdapter : IXrayInventory, IXrayInbounds, IXrayClients, IXrayClientPolicyWriter, IXraySubscriptionPolicy
{
    private readonly XuiConnection _connection;

    /// <summary>
    /// ctor
    /// </summary>
    public XuiAdapter(XuiConnection connection)
    {
        _connection = connection;
    }

    public async Task<IReadOnlyList<XrayInbound>> ListInboundsAsync(CancellationToken ct)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        var rows = await ReadInboundsAsync(session, ct).ConfigureAwait(false);
        return [.. rows.Select(row => row.Inbound)];
    }

    public async Task<IReadOnlyList<XrayHostGroup>> ListHostsAsync(CancellationToken ct, string? panelId = null)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        if (panelId is not null)
        {
            CheckPanel(session, panelId);
        }

        var json = await session.Api.GetAsync("hosts/list", ct).ConfigureAwait(false);
        var groups = XuiJson.List(json);
        return [.. groups.Select(HostGroup)];
    }

    public async Task<IReadOnlyList<XrayClient>> ListClientsAsync(int inboundId, CancellationToken ct)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        var rows = await ReadInboundsAsync(session, ct).ConfigureAwait(false);
        var row = rows.SingleOrDefault(item => item.Inbound.Id == inboundId) ?? throw new XrayFailure("xray-inbound-missing");
        return [.. Clients(row).Select(Client)];
    }

    public async Task<XraySubscriptionAccess> ReadAccessAsync(XrayClientIdentity identity, CancellationToken ct)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        CheckPanel(session, identity.PanelId);
        var route = "clients/get/" + Uri.EscapeDataString(identity.Email);
        var record = await session.Api.GetAsync(route, ct).ConfigureAwait(false);
        var client = XuiJson.Field(record, "client");
        var uuid = XuiJson.String(client, "uuid");
        if (!Guid.TryParse(uuid, out var saved) || saved != identity.Credential || !XrayClientState.IsEmail(client, identity.Email))
        {
            throw new XrayFailure("xray-identity-conflict");
        }

        var limit = XuiJson.Number(client, "limitHwid");
        var outerLimit = XuiJson.Number(record, "limitHwid");
        var hosts = XuiJson.Field(record, "hostIds");
        hosts = hosts.ValueKind == JsonValueKind.Undefined ? XuiJson.Field(client, "hostIds") : hosts;
        var ids = hosts.ValueKind == JsonValueKind.Array
            ? hosts.EnumerateArray().Select(id => id.ToString()).ToHashSet(StringComparer.Ordinal)
            : null;
        return new XraySubscriptionAccess(limit <= 0 && outerLimit <= 0, ids is { Count: > 0 } ? ids : null);
    }

    public Task<XrayChange<XrayInbound>> EnsureInboundAsync(XrayInboundCreate request, CancellationToken ct) =>
        WriteAsync<XrayInbound>((session, token) => EnsureInboundAsync(session, request, token), ct);

    public Task<XrayChange<XrayInbound>> SetInboundEnabledAsync(XrayInboundState request, CancellationToken ct) =>
        WriteAsync<XrayInbound>((session, token) => UpdateInboundAsync(
            session, request.OperationId, request.Id, request.Enabled, null, token), ct);

    public Task<XrayChange<XrayInbound>> RenameInboundAsync(XrayInboundName request, CancellationToken ct) =>
        WriteAsync<XrayInbound>((session, token) => UpdateInboundAsync(
            session, request.OperationId, request.Id, null, request.Remark, token), ct);

    public Task<XrayChange<XrayClient>> EnsureVlessClientAsync(XrayClientCreate request, CancellationToken ct) =>
        WriteAsync<XrayClient>((session, token) => EnsureClientAsync(session, request, token), ct);

    private static async Task<XrayChange<XrayInbound>> EnsureInboundAsync(
        XuiSession session,
        XrayInboundCreate request,
        CancellationToken ct)
    {
        if (request.OperationId == Guid.Empty || request.Port is < 1 or > 65535
            || request.Protocol is not ("vless" or "vmess" or "trojan" or "shadowsocks" or "mixed")
            || request.Settings.ValueKind != JsonValueKind.Object
            || request.StreamSettings.ValueKind != JsonValueKind.Object
            || request.Sniffing.ValueKind != JsonValueKind.Object
            || XuiJson.Field(request.Settings, "clients") is { ValueKind: JsonValueKind.Array } clients && clients.GetArrayLength() > 0)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Rejected, Code: "xray-inbound-request");
        }

        var tag = ManagedName(request.OperationId);
        var current = await FindAsync(ct).ConfigureAwait(false);
        if (current is not null)
        {
            return current;
        }

        var payload = new
        {
            tag,
            request.Remark,
            request.Protocol,
            request.Listen,
            request.Port,
            enable = request.Enabled,
            settings = request.Settings.GetRawText(),
            streamSettings = request.StreamSettings.GetRawText(),
            sniffing = request.Sniffing.GetRawText()
        };

        return await CommitAsync(session, "inbounds/add", payload, FindAsync, ct).ConfigureAwait(false);

        async Task<XrayChange<XrayInbound>?> FindAsync(CancellationToken token)
        {
            var rows = await ReadInboundsAsync(session, token).ConfigureAwait(false);
            var current = rows.SingleOrDefault(row => row.Inbound.Tag == tag);
            if (current is null)
            {
                return null;
            }

            var inbound = current.Inbound;
            if (!inbound.Local || inbound.Protocol != request.Protocol || inbound.Listen != request.Listen
                || inbound.Port != request.Port || inbound.Enabled != request.Enabled || inbound.Remark != request.Remark)
            {
                return Conflict<XrayInbound>();
            }

            var settings = Config(current, "settings");
            var stream = Config(current, "streamSettings");
            var sniffing = Config(current, "sniffing");
            return MatchesConfig(request.Settings, settings, skipClients: true)
                && MatchesConfig(request.StreamSettings, stream) && MatchesConfig(request.Sniffing, sniffing)
                ? Recorded(inbound)
                : Conflict<XrayInbound>();
        }
    }

    private static async Task<XrayChange<XrayInbound>> UpdateInboundAsync(
        XuiSession session,
        Guid operationId,
        int id,
        bool? enabled,
        string? remark,
        CancellationToken ct)
    {
        if (operationId == Guid.Empty || id <= 0)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Rejected, Code: "xray-inbound-request");
        }

        if (!await session.Api.IsAllowedAsync("clients/list/paged?page=1&pageSize=1", ct).ConfigureAwait(false))
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Rejected, Code: "xray-forbidden");
        }

        var tag = ManagedName(operationId);
        var rows = await ReadInboundsAsync(session, ct).ConfigureAwait(false);
        var current = rows.SingleOrDefault(row => row.Inbound.Id == id);
        if (current is null || !current.Inbound.Local || current.Inbound.Tag != tag)
        {
            return Conflict<XrayInbound>();
        }

        if (Matches(current.Inbound))
        {
            return Recorded(current.Inbound);
        }

        var inboundId = id.ToString(CultureInfo.InvariantCulture);
        if (enabled is { } desiredState)
        {
            var state = new { enable = desiredState };
            var endpoint = "inbounds/setEnable/" + inboundId;
            return await CommitAsync(session, endpoint, state, FindAsync, ct).ConfigureAwait(false);
        }

        var storedJson = current.Data.GetRawText();
        var patch = JsonNode.Parse(storedJson)!.AsObject();
        patch.Remove("clientStats");
        patch["remark"] = remark;
        foreach (var field in new[] { "settings", "streamSettings", "sniffing" })
        {
            if (patch[field] is JsonObject value)
            {
                patch[field] = value.ToJsonString();
            }
        }

        var route = "inbounds/update/" + inboundId;
        return await CommitAsync(session, route, patch, FindAsync, ct).ConfigureAwait(false);

        bool Matches(XrayInbound inbound) =>
            (enabled is null || inbound.Enabled == enabled) && (remark is null || inbound.Remark == remark);

        async Task<XrayChange<XrayInbound>?> FindAsync(CancellationToken token)
        {
            var observed = await ReadInboundsAsync(session, token).ConfigureAwait(false);
            var row = observed.SingleOrDefault(item => item.Inbound.Id == id);
            return row is not null && row.Inbound.Local && row.Inbound.Tag == tag && Matches(row.Inbound)
                ? Recorded(row.Inbound)
                : null;
        }
    }

    public Task<XrayChange<XrayClient>> DetachVlessClientAsync(XrayClientCreate request, CancellationToken ct) =>
        WriteAsync<XrayClient>((session, token) => DetachClientAsync(session, request, token), ct);

    private static async Task<XrayChange<XrayClient>> DetachClientAsync(
        XuiSession session,
        XrayClientCreate request,
        CancellationToken ct)
    {
        if (request.PanelId is { } panelId)
        {
            CheckPanel(session, panelId);
        }

        var email = request.ProviderEmail ?? ManagedName(request.OperationId);
        var current = await DetachedAsync(ct).ConfigureAwait(false);
        if (current is not null)
        {
            return current;
        }

        var payload = new { inboundIds = new[] { request.InboundId } };
        var route = "clients/" + Uri.EscapeDataString(email) + "/detach";
        return await CommitAsync<XrayClient>(session, route, payload, DetachedAsync, ct).ConfigureAwait(false);

        async Task<XrayChange<XrayClient>?> DetachedAsync(CancellationToken token)
        {
            var inbounds = await ReadInboundsAsync(session, token).ConfigureAwait(false);
            var target = inbounds.SingleOrDefault(row => row.Inbound.Id == request.InboundId);
            if (target is null && inbounds.Any(row => row.Inbound.Tag == request.InboundTag)
                || target is not null && (!target.Inbound.Local || target.Inbound.Tag != request.InboundTag))
            {
                return Conflict<XrayClient>();
            }

            var member = target is null ? default : Clients(target).FirstOrDefault(one =>
                string.Equals(XuiJson.String(one, "email"), email, StringComparison.OrdinalIgnoreCase));
            if (member.ValueKind == JsonValueKind.Undefined)
            {
                return new XrayChange<XrayClient>(XrayChangeState.Recorded);
            }

            var assigned = XuiJson.String(member, "id");
            return Guid.TryParse(assigned, out var held) && held == request.Credential ? null : Conflict<XrayClient>();
        }
    }

    private static async Task<XrayChange<XrayClient>> EnsureClientAsync(
        XuiSession session,
        XrayClientCreate request,
        CancellationToken ct)
    {
        if (request.OperationId == Guid.Empty || request.Credential == Guid.Empty || request.InboundId <= 0)
        {
            return new XrayChange<XrayClient>(XrayChangeState.Rejected, Code: "xray-client-request");
        }

        if (request.PanelId is { } panelId)
        {
            CheckPanel(session, panelId);
        }

        var email = request.ProviderEmail ?? ManagedName(request.OperationId);
        var current = await FindAsync(ct).ConfigureAwait(false);
        if (current is not null)
        {
            return current;
        }

        var inboundIds = new[] { request.InboundId };
        if (request.AttachExisting)
        {
            var escapedEmail = Uri.EscapeDataString(email);
            var lookup = "clients/get/" + escapedEmail;
            var record = await session.Api.GetAsync(lookup, ct).ConfigureAwait(false);
            var storedClient = XuiJson.Field(record, "client");
            var storedCredential = XuiJson.String(storedClient, "uuid");
            if (!Guid.TryParse(storedCredential, out var stored) || stored != request.Credential)
            {
                return Conflict<XrayClient>();
            }

            var route = "clients/" + escapedEmail + "/attach";
            var attachment = new { inboundIds };
            return await CommitAsync(session, route, attachment, FindAsync, ct).ConfigureAwait(false);
        }

        var payload = new
        {
            client = new { email, id = request.Credential, enable = true },
            inboundIds
        };

        return await CommitAsync(session, "clients/add", payload, FindAsync, ct).ConfigureAwait(false);

        async Task<XrayChange<XrayClient>?> FindAsync(CancellationToken token)
        {
            var rows = await ReadInboundsAsync(session, token).ConfigureAwait(false);
            var target = rows.SingleOrDefault(row => row.Inbound.Id == request.InboundId);
            if (target is null || !target.Inbound.Local || target.Inbound.Protocol != "vless"
                || target.Inbound.Tag != request.InboundTag)
            {
                return Conflict<XrayClient>();
            }

            var member = Clients(target).FirstOrDefault(item =>
                string.Equals(XuiJson.String(item, "email"), email, StringComparison.OrdinalIgnoreCase));
            if (member.ValueKind == JsonValueKind.Undefined)
            {
                var existing = rows.SelectMany(Clients).Where(item =>
                    string.Equals(XuiJson.String(item, "email"), email, StringComparison.OrdinalIgnoreCase));
                if (existing.Any(item => !MatchesCredential(item, request.Credential)))
                {
                    return Conflict<XrayClient>();
                }
                return null;
            }

            var id = XuiJson.String(member, "id");
            if (!Guid.TryParse(id, out var stored) || stored != request.Credential)
            {
                return Conflict<XrayClient>();
            }

            var client = Client(member);
            return Recorded(client);
        }
    }

    public Task<XrayChange<XrayClient>> SetPolicyAsync(
        XrayClientIdentity identity,
        XrayClientPolicy policy,
        IReadOnlyDictionary<int, string> inbounds,
        CancellationToken ct) =>
        WriteAsync<XrayClient>((session, token) => SetPolicyAsync(session, identity, policy, inbounds, token), ct);

    private static async Task<XrayChange<XrayClient>> SetPolicyAsync(
        XuiSession session,
        XrayClientIdentity identity,
        XrayClientPolicy policy,
        IReadOnlyDictionary<int, string> inbounds,
        CancellationToken ct)
    {
        CheckPanel(session, identity.PanelId);
        var current = await FindAsync(ct).ConfigureAwait(false);
        if (current is not null)
        {
            return current;
        }

        var route = "clients/update/" + Uri.EscapeDataString(identity.Email);
        var fields = new
        {
            enable = policy.Enabled, expiryTime = policy.ExpiryTime, totalGB = policy.TrafficLimit, limitIp = policy.IpLimit, policy.Group
        };
        return await CommitAsync(session, route, fields, FindAsync, ct).ConfigureAwait(false);

        async Task<XrayChange<XrayClient>?> FindAsync(CancellationToken token)
        {
            var rows = await ReadInboundsAsync(session, token).ConfigureAwait(false);
            var memberships = rows.SelectMany(row => Clients(row)
                .Where(member => string.Equals(XuiJson.String(member, "email"), identity.Email, StringComparison.OrdinalIgnoreCase))
                .Select(member => (row.Inbound, Member: member))).ToArray();
            if (memberships.Length == 0)
            {
                return new XrayChange<XrayClient>(XrayChangeState.Rejected, Code: "xray-client-missing");
            }
            if (memberships.Any(item => !item.Inbound.Local || item.Inbound.Protocol != "vless"
                || !inbounds.TryGetValue(item.Inbound.Id, out var tag) || tag != item.Inbound.Tag
                || !MatchesCredential(item.Member, identity.Credential)))
            {
                return Conflict<XrayClient>();
            }

            var confirmed = memberships.All(item => XrayClientState.Policy(item.Member) == policy);
            var client = new XrayClient(identity.Email, policy.Enabled);
            return confirmed ? Recorded(client) : null;
        }
    }

    private static bool MatchesCredential(JsonElement client, Guid credential)
    {
        var id = XuiJson.String(client, "id");
        return Guid.TryParse(id, out var held) && held == credential;
    }

    private async Task<XrayChange<T>> WriteAsync<T>(
        Func<XuiSession, CancellationToken, Task<XrayChange<T>>> write,
        CancellationToken ct) where T : class
    {
        await _connection.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
            if (!session.TestedVersion)
            {
                return new XrayChange<T>(XrayChangeState.Rejected, Code: "xray-version");
            }

            return await write(session, ct).ConfigureAwait(false);
        }
        catch (XrayFailure ex)
        {
            return new XrayChange<T>(XrayChangeState.Rejected, Code: ex.Code);
        }
        finally
        {
            _connection.WriteGate.Release();
        }
    }

    private static async Task<XrayChange<T>> CommitAsync<T>(
        XuiSession session,
        string route,
        object payload,
        Func<CancellationToken, Task<XrayChange<T>?>> verify,
        CancellationToken ct) where T : class
    {
        var failure = string.Empty;
        try
        {
            await session.Api.PostAsync(route, payload, ct).ConfigureAwait(false);
        }
        catch (XrayFailure ex) when (ex.Code is "xray-unauthorized" or "xray-forbidden" or "xray-route" or "xray-tls")
        {
            return new XrayChange<T>(XrayChangeState.Rejected, Code: ex.Code);
        }
        catch (XrayFailure ex)
        {
            failure = ex.Code;
        }

        try
        {
            var current = await verify(ct).ConfigureAwait(false);
            if (current is not null)
            {
                return current;
            }

            if (failure == "xray-rejected")
            {
                return new XrayChange<T>(XrayChangeState.Rejected, Code: failure);
            }
        }
        catch (XrayFailure ex)
        {
            return new XrayChange<T>(XrayChangeState.Unknown, Code: ex.Code);
        }

        return new XrayChange<T>(XrayChangeState.Unknown, Code: failure.Length == 0 ? "xray-not-confirmed" : failure);
    }

    private static async Task<IReadOnlyList<InboundRow>> ReadInboundsAsync(XuiSession session, CancellationToken ct)
    {
        var json = await session.Api.GetAsync("inbounds/list", ct).ConfigureAwait(false);
        var rows = XuiJson.List(json);
        return [.. rows.Select(item => Inbound(item, session.PanelId))];
    }

    private static InboundRow Inbound(JsonElement item, string panelId)
    {
        var id = XuiJson.Number(item, "id");
        var tag = XuiJson.String(item, "tag");
        var remark = XuiJson.String(item, "remark");
        var protocol = XuiJson.String(item, "protocol");
        var listen = XuiJson.String(item, "listen");
        var port = XuiJson.Number(item, "port");
        var enabled = XuiJson.Flag(item, "enable");
        var origin = XuiJson.String(item, "originNodeGuid");
        var local = XuiJson.Number(item, "nodeId") == 0 && (origin.Length == 0 || origin == panelId);
        if (id <= 0 || tag.Length == 0 || protocol.Length == 0)
        {
            throw new XrayFailure("xray-response");
        }

        var inbound = new XrayInbound(id, tag, remark, protocol, listen, port, enabled, local);
        return new InboundRow(inbound, item);
    }

    private static IReadOnlyList<JsonElement> Clients(InboundRow row)
    {
        var settings = Config(row, "settings");
        var clients = XuiJson.Field(settings, "clients");
        return clients.ValueKind == JsonValueKind.Undefined ? [] : XuiJson.List(clients);
    }

    private static JsonElement Config(InboundRow row, string name)
    {
        var settings = XuiJson.Field(row.Data, name);
        if (settings.ValueKind != JsonValueKind.String)
        {
            return settings;
        }

        try
        {
            var text = settings.GetString()!;
            using var json = JsonDocument.Parse(text);
            return json.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new XrayFailure("xray-response");
        }
    }

    private static bool MatchesConfig(JsonElement requested, JsonElement saved, bool skipClients = false)
    {
        if (requested.ValueKind != saved.ValueKind)
        {
            return false;
        }

        if (requested.ValueKind != JsonValueKind.Object)
        {
            return JsonElement.DeepEquals(requested, saved);
        }

        foreach (var entry in requested.EnumerateObject())
        {
            if (skipClients && entry.NameEquals("clients"))
            {
                continue;
            }

            var current = XuiJson.Field(saved, entry.Name);
            if (!MatchesConfig(entry.Value, current))
            {
                return false;
            }
        }

        return true;
    }

    private static XrayClient Client(JsonElement item)
    {
        var email = XuiJson.String(item, "email");
        var enabled = XuiJson.Flag(item, "enable");
        return new XrayClient(email, enabled);
    }

    private static XrayHostGroup HostGroup(JsonElement item)
    {
        var id = XuiJson.String(item, "groupId");
        var inbounds = XuiJson.List(XuiJson.Field(item, "inboundIds")).Select(value => value.GetInt32()).ToArray();
        var hosts = XuiJson.List(XuiJson.Field(item, "hosts")).Select(value => value.GetString()!).ToArray();
        var port = XuiJson.Number(item, "port");
        var disabled = XuiJson.Flag(item, "isDisabled");
        var hidden = XuiJson.Flag(item, "isHidden");
        var sort = XuiJson.Number(item, "sortOrder");
        var remark = XuiJson.String(item, "remark");
        var security = XuiJson.String(item, "security");
        var sni = XuiJson.String(item, "sni");
        var host = XuiJson.String(item, "hostHeader");
        var path = XuiJson.String(item, "path");
        var fingerprint = XuiJson.String(item, "fingerprint");
        var alpn = XuiJson.String(item, "alpn");
        var addressSni = XuiJson.Flag(item, "overrideSniFromAddress");
        var emptySni = XuiJson.Flag(item, "keepSniBlank");
        var options = new XrayHostOptions(security, sni, host, path, fingerprint, alpn, addressSni, emptySni);
        return new XrayHostGroup(id, inbounds, hosts, port, disabled, hidden, sort, remark, options);
    }

    private static string ManagedName(Guid id) => "ag-" + id.ToString("N");

    private static XrayChange<T> Recorded<T>(T value) where T : class => new(XrayChangeState.Recorded, value);

    private static XrayChange<T> Conflict<T>() where T : class => new(XrayChangeState.Conflict, Code: "xray-identity-conflict");

    private sealed record InboundRow(XrayInbound Inbound, JsonElement Data);
}
