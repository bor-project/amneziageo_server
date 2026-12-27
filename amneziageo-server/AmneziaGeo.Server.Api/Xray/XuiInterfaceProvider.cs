using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class XuiAdapter : IXrayInterfaceReader, IXrayInterfaceWriter
{
    private const string AdminProbe = "clients/list/paged?page=1&pageSize=1";

    public async Task<XrayInterfaceInventory> ReadInterfacesAsync(bool management, CancellationToken ct)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        var rows = await ReadInboundsAsync(session, ct).ConfigureAwait(false);
        var admin = management && session.TestedVersion && await session.Api.IsAllowedAsync(AdminProbe, ct).ConfigureAwait(false);
        return new XrayInterfaceInventory(session.PanelId, session.Api.Address, session.CoreState, management && session.TestedVersion,
            admin, [.. rows.Select(Snapshot)]);
    }

    public async Task<XrayDependencies> ReadDependenciesAsync(
        XrayInterfaceInventory inventory,
        XrayInterfaceSnapshot inbound,
        CancellationToken ct)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        CheckPanel(session, inventory.PanelId);
        return await ReadDependenciesAsync(session, inventory.Inbounds, inbound, ct).ConfigureAwait(false);
    }

    public Task<XrayChange<XrayInbound>> ApplyInterfaceAsync(XrayOperation operation, CancellationToken ct) =>
        WriteAsync<XrayInbound>((session, token) => ApplyInterfaceAsync(session, operation, token), ct);

    private static async Task<XrayChange<XrayInbound>> ApplyInterfaceAsync(
        XuiSession session,
        XrayOperation operation,
        CancellationToken ct)
    {
        CheckPanel(session, operation.PanelId);
        var inbounds = await ReadInboundsAsync(session, ct).ConfigureAwait(false);
        if (operation.Action == "create")
        {
            var fields = operation.Fields!;
            var existing = inbounds.SingleOrDefault(item => item.Inbound.Tag == operation.Tag);
            if (existing is null)
            {
                CheckPort(inbounds, fields.Listen, fields.Port, null);
            }

            var request = XrayInterfaceBuilder.Create(operation.Id, fields);
            return await EnsureInboundAsync(session, request, ct).ConfigureAwait(false);
        }

        if (!await session.Api.IsAllowedAsync(AdminProbe, ct).ConfigureAwait(false))
        {
            throw new XrayFailure("xray-forbidden");
        }

        var row = inbounds.SingleOrDefault(item => item.Inbound.Id == operation.InboundId);
        if (row is null)
        {
            return operation.Action == "delete" && inbounds.All(item => item.Inbound.Tag != operation.Tag)
                ? new XrayChange<XrayInbound>(XrayChangeState.Recorded)
                : Conflict<XrayInbound>();
        }
        if (!row.Inbound.Local || row.Inbound.Tag != operation.Tag)
        {
            return Conflict<XrayInbound>();
        }

        var current = Snapshot(row);
        if (Achieved(current, operation))
        {
            return Recorded(current.Inbound);
        }
        if (current.Revision != operation.InboundRevision)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-revision");
        }

        var addressChanged = operation.Action == "edit" &&
            (current.Inbound.Listen != operation.Fields!.Listen || current.Inbound.Port != operation.Fields.Port);
        if (addressChanged || operation.Action == "switch" && operation.Enabled == true)
        {
            var listen = operation.Fields?.Listen ?? current.Inbound.Listen;
            var port = operation.Fields?.Port ?? current.Inbound.Port;
            CheckPort(inbounds, listen, port, current.Inbound.Id);
        }

        if (ChecksDependencies(operation.Action, operation.Enabled, addressChanged))
        {
            var snapshots = inbounds.Select(Snapshot).ToArray();
            var dependencies = await ReadDependenciesAsync(session, snapshots, current, ct).ConfigureAwait(false);
            if (DependencyBlock(operation.Action, current, dependencies) is { } blocked)
            {
                throw new XrayFailure(blocked);
            }
        }

        var id = current.Inbound.Id.ToString(CultureInfo.InvariantCulture);
        var (route, payload) = operation.Action switch
        {
            "edit" => ("inbounds/update/" + id, (object)XrayInterfaceBuilder.Patch(current, operation.Fields!)),
            "switch" => ("inbounds/setEnable/" + id, new { enable = operation.Enabled!.Value }),
            "delete" => ("inbounds/del/" + id, new object()),
            _ => throw new XrayFailure("xray-inbound-request")
        };
        return await CommitAsync<XrayInbound>(session, route, payload, ConfirmAsync, ct).ConfigureAwait(false);

        async Task<XrayChange<XrayInbound>?> ConfirmAsync(CancellationToken token)
        {
            var observed = await ReadInboundsAsync(session, token).ConfigureAwait(false);
            var found = observed.SingleOrDefault(item => item.Inbound.Id == current.Inbound.Id);
            if (found is null)
            {
                return operation.Action == "delete" && observed.All(item => item.Inbound.Tag != operation.Tag)
                    ? Recorded(current.Inbound)
                    : null;
            }

            var snapshot = Snapshot(found);
            return found.Inbound.Local && found.Inbound.Tag == operation.Tag && Achieved(snapshot, operation)
                ? Recorded(found.Inbound)
                : null;
        }
    }

    internal static bool ChecksDependencies(string action, bool? enabled, bool addressChanged) =>
        action == "delete" || action == "switch" && enabled == false || action == "edit" && addressChanged;

    internal static string? DependencyBlock(string action, XrayInterfaceSnapshot inbound, XrayDependencies dependencies)
    {
        if (dependencies.FallBacks)
        {
            return "xray-fallbacks";
        }
        if (action == "delete" && (inbound.Inbound.Enabled || inbound.ClientCount > 0 || dependencies.Hosts || dependencies.Rules))
        {
            return "xray-in-use";
        }
        return null;
    }

    internal static bool PreservesTag(XrayInterfaceSnapshot current, XrayInterfaceFields fields) =>
        current.Inbound.Port == fields.Port
        || !current.Inbound.Tag.StartsWith("inbound-", StringComparison.Ordinal);

    internal static void CheckPort(XrayInterfaceInventory inventory, string listen, int port, int? id)
    {
        if (inventory.Inbounds.Any(row => PortOverlap(row.Inbound, row.Stream, listen, port, id)))
        {
            throw new XrayFailure("xray-port-conflict");
        }
    }

    private static void CheckPort(IReadOnlyList<InboundRow> rows, string listen, int port, int? id)
    {
        if (rows.Any(row => PortOverlap(row.Inbound, Config(row, "streamSettings"), listen, port, id)))
        {
            throw new XrayFailure("xray-port-conflict");
        }
    }

    private static bool PortOverlap(XrayInbound row, JsonElement stream, string listen, int port, int? id)
    {
        var network = XuiJson.String(stream, "network");
        return row.Local && row.Enabled && row.Id != id && row.Port == port
            && row.Protocol is not ("wireguard" or "amneziawg" or "hysteria" or "tuic" or "tun")
            && network is not ("kcp" or "mkcp" or "hysteria")
            && XrayInterfaceBuilder.Overlaps(row.Listen, listen);
    }

    private static bool Achieved(XrayInterfaceSnapshot row, XrayOperation operation) => operation.Action switch
    {
        "edit" => XrayInterfaceBuilder.Matches(row, operation.Fields!),
        "switch" => row.Inbound.Enabled == operation.Enabled,
        _ => false
    };

    private static void CheckPanel(XuiSession session, string panelId)
    {
        if (session.PanelId != panelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }
    }

    private static async Task<XrayDependencies> ReadDependenciesAsync(
        XuiSession session,
        IReadOnlyList<XrayInterfaceSnapshot> inbounds,
        XrayInterfaceSnapshot inbound,
        CancellationToken ct)
    {
        var row = inbound.Inbound;
        var ids = inbounds.Select(one => one.Inbound.Id).ToArray();
        var legacyFallback = inbounds.Any(one => InlineFallback(one, row));
        var fallback = false;
        foreach (var batch in ids.Chunk(8))
        {
            var reads = batch.Select(id => HasFallbackAsync(session, row.Id, id, ct));
            var matches = await Task.WhenAll(reads).ConfigureAwait(false);
            if (matches.Any(value => value))
            {
                fallback = true;
                break;
            }
        }

        var hostRows = await session.Api.GetAsync("hosts/list", ct).ConfigureAwait(false);
        var groups = XuiJson.List(hostRows);
        var hasHosts = groups.Select(HostGroup).Any(group => group.InboundIds.Contains(row.Id));
        var tagRequest = new { inboundId = row.Id, newTag = row.Tag };
        var tagCheck = await session.Api.PostAsync("inbounds/checkTag", tagRequest, ct).ConfigureAwait(false);
        var hasRules = XuiJson.Number(tagCheck, "routingRefs") > 0 || XuiJson.Number(tagCheck, "loopbackRefs") > 0;
        var config = await session.Api.GetAsync("server/getConfigJson", ct).ConfigureAwait(false);
        if (config.ValueKind != JsonValueKind.Object)
        {
            throw new XrayFailure("xray-response");
        }
        return new XrayDependencies(fallback || legacyFallback, hasHosts, hasRules || ReferencesTag(config, row.Tag));
    }

    private static async Task<bool> HasFallbackAsync(XuiSession session, int target, int master, CancellationToken ct)
    {
        var id = master.ToString(CultureInfo.InvariantCulture);
        var rows = await session.Api.GetAsync("inbounds/" + id + "/fallbacks", ct).ConfigureAwait(false);
        var fallbacks = XuiJson.List(rows);
        return fallbacks.Any(row => master == target || XuiJson.Number(row, "childId") == target);
    }

    private static bool InlineFallback(XrayInterfaceSnapshot owner, XrayInbound target)
    {
        var fallbacks = XuiJson.Field(owner.Settings, "fallbacks");
        if (fallbacks.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var port = target.Port.ToString(CultureInfo.InvariantCulture);
        return fallbacks.EnumerateArray().Any(item => owner.Inbound.Id == target.Id || Destination(item, port));

        static bool Destination(JsonElement fallback, string port)
        {
            var value = XuiJson.Field(fallback, "dest");
            var dest = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ToString();
            return dest == port || dest.EndsWith(":" + port, StringComparison.Ordinal);
        }
    }

    private static bool ReferencesTag(JsonElement element, string tag)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().Any(child => ReferencesTag(child, tag));
        }
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        return element.EnumerateObject().Any(field =>
            (field.NameEquals("inboundTag") || field.NameEquals("inboundTags")) &&
            (field.Value.ValueKind == JsonValueKind.String && field.Value.GetString() == tag
                || XrayInterfaceBuilder.Strings(field.Value).Contains(tag))
            || ReferencesTag(field.Value, tag));
    }

    private static XrayInterfaceSnapshot Snapshot(InboundRow row)
    {
        var inbound = row.Inbound;
        var settings = Config(row, "settings");
        var stream = Config(row, "streamSettings");
        var sniffing = Config(row, "sniffing");
        var transport = XuiJson.Field(stream, "xhttpSettings");
        var reality = XuiJson.Field(stream, "realitySettings");
        var target = XuiJson.String(reality, "target");
        var mode = XuiJson.String(transport, "mode");
        var path = XuiJson.String(transport, "path");
        var fields = new XrayInterfaceFields(inbound.Remark, inbound.Listen, inbound.Port,
            XuiJson.String(transport, "host"), EmptyAs(path, "/"), EmptyAs(mode, "auto"),
            EmptyAs(target, XuiJson.String(reality, "dest")), XrayInterfaceBuilder.Strings(XuiJson.Field(reality, "serverNames")),
            XrayInterfaceBuilder.Strings(XuiJson.Field(reality, "shortIds")), null, string.Empty, null);
        var editable = inbound.Local && inbound.Protocol == "vless"
            && XuiJson.String(stream, "network") == "xhttp" && XuiJson.String(stream, "security") == "reality"
            && settings.ValueKind == JsonValueKind.Object && sniffing.ValueKind == JsonValueKind.Object
            && transport.ValueKind == JsonValueKind.Object && reality.ValueKind == JsonValueKind.Object;
        var clients = Clients(row);
        var load = new
        {
            inbound, settings, stream, sniffing,
            disableFlow = XuiJson.Flag(row.Data, "disableFlow"),
            excludeFromSubscription = XuiJson.Flag(row.Data, "excludeFromSubscription"),
            subSortIndex = XuiJson.Number(row.Data, "subSortIndex")
        };
        var payload = JsonSerializer.Serialize(load);
        var revision = ConfigDraftStore.PayloadRevision(payload);
        var hasKey = XuiJson.String(reality, "privateKey").Length != 0;
        return new XrayInterfaceSnapshot(inbound, revision, fields, editable, hasKey, clients.Count,
            clients.Count(one => XuiJson.Flag(one, "enable")), row.Data, settings, stream, sniffing);

        static string EmptyAs(string value, string fallback) => value.Length == 0 ? fallback : value;
    }
}
