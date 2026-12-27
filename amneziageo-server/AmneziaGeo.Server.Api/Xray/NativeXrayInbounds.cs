using System.Text.Json;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayInterfaceCommitter
{
    Task<XrayChange<XrayInbound>> CommitInterfaceAsync(
        XrayOperation operation,
        Action<AppDbContext, XrayInbound?> stage,
        CancellationToken ct);
}

internal sealed class NativeXrayInbounds : IXrayInterfaceReader, IXrayInterfaceWriter, IXrayInventory, IXrayInterfaceCommitter
{
    private static readonly XrayDependencies NoExternalDependencies = new(false, false, false);
    private readonly NativeXrayRuntime _runtime;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXrayInbounds(NativeXrayRuntime runtime)
    {
        _runtime = runtime;
    }

    public bool OwnsInbounds => true;

    public async Task<bool> IsCurrentAsync(string panelId, CancellationToken ct)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        return state.PanelId == panelId;
    }

    public async Task<XrayInterfaceInventory> ReadInterfacesAsync(bool management, CancellationToken ct)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        var snapshots = state.Inbounds.Select(item => Snapshot(state, item)).ToArray();
        return new XrayInterfaceInventory(state.PanelId, string.Empty, _runtime.CoreState, management, management, snapshots);
    }

    public Task<XrayDependencies> ReadDependenciesAsync(
        XrayInterfaceInventory inventory,
        XrayInterfaceSnapshot inbound,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(NoExternalDependencies);
    }

    public async Task<IReadOnlyList<XrayInbound>> ListInboundsAsync(CancellationToken ct)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        return [.. state.Inbounds.Select(Inbound)];
    }

    public async Task<IReadOnlyList<XrayHostGroup>> ListHostsAsync(CancellationToken ct, string? panelId = null)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        if (panelId is not null && panelId != state.PanelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }

        return [.. state.Inbounds.SelectMany(item => item.Fields.PublishedVariants ?? [])];
    }

    public Task<XrayChange<XrayInbound>> ApplyInterfaceAsync(XrayOperation operation, CancellationToken ct) =>
        _runtime.ChangeAsync(state => Apply(state, operation), ct);

    public Task<XrayChange<XrayInbound>> CommitInterfaceAsync(
        XrayOperation operation,
        Action<AppDbContext, XrayInbound?> stage,
        CancellationToken ct) =>
        _runtime.ChangeAsync(state => Apply(state, operation), ct, stage: stage);

    internal static XrayChange<XrayInbound> Apply(NativeXrayState state, XrayOperation operation)
    {
        if (operation.PanelId != state.PanelId)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-panel-changed");
        }

        var rows = state.Inbounds;
        if (operation.Action == "create")
        {
            return Create(state, operation);
        }

        var index = rows.FindIndex(item => item.Id == operation.InboundId);
        if (index < 0 && operation.Action == "delete" && rows.All(item => item.Tag != operation.Tag))
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Recorded);
        }
        if (index < 0 || rows[index].Tag != operation.Tag)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-identity-conflict");
        }

        var current = rows[index];
        var snapshot = Snapshot(state, current);
        var achieved = operation.Action switch
        {
            "switch" => current.Enabled == operation.Enabled,
            "edit" when operation.Fields is { } fields => Matches(snapshot, fields),
            _ => false
        };
        if (achieved)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Recorded, snapshot.Inbound);
        }
        if (snapshot.Revision != operation.InboundRevision)
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-revision");
        }

        if (operation.Action == "delete")
        {
            var blocked = XrayInterfaceBuilder.DependencyBlock(operation.Action, snapshot, NoExternalDependencies);
            if (blocked is not null)
            {
                return new XrayChange<XrayInbound>(XrayChangeState.Rejected, Code: blocked);
            }
            rows.RemoveAt(index);
            return new XrayChange<XrayInbound>(XrayChangeState.Recorded, snapshot.Inbound);
        }

        var next = operation.Action switch
        {
            "switch" when operation.Enabled is { } enabled => current with { Enabled = enabled },
            "edit" when operation.Fields is { } fields => current with
            {
                Fields = fields with { PrivateKey = fields.PrivateKey ?? current.Fields.PrivateKey }
            },
            _ => throw new XrayFailure("xray-inbound-request")
        };
        if (operation.Action == "edit" && HasVariantConflict(state, next.Fields, next.Id))
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-variants");
        }
        if (next.Enabled || current.Fields.Port != next.Fields.Port || current.Fields.Listen != next.Fields.Listen)
        {
            CheckPort(state, next.Fields, next.Id);
        }
        rows[index] = next;
        var updated = Inbound(next);
        return new XrayChange<XrayInbound>(XrayChangeState.Recorded, updated);
    }

    private static XrayChange<XrayInbound> Create(NativeXrayState state, XrayOperation operation)
    {
        var fields = operation.Fields ?? throw new XrayFailure("xray-fields");
        var existing = state.Inbounds.SingleOrDefault(item => item.Tag == operation.Tag);
        var id = existing?.Id ?? state.NextId;
        fields = ForInbound(fields, id);
        if (existing is not null)
        {
            var current = Snapshot(state, existing);
            return Matches(current, fields)
                ? new XrayChange<XrayInbound>(XrayChangeState.Recorded, current.Inbound)
                : new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-identity-conflict");
        }

        if (HasVariantConflict(state, fields, null))
        {
            return new XrayChange<XrayInbound>(XrayChangeState.Conflict, Code: "xray-variants");
        }

        CheckPort(state, fields, null);
        var row = new NativeXrayInbound(id, operation.Tag, fields, false);
        state.NextId++;
        state.Inbounds.Add(row);
        var created = Inbound(row);
        return new XrayChange<XrayInbound>(XrayChangeState.Recorded, created);
    }

    internal static XrayInterfaceFields ForInbound(XrayInterfaceFields fields, int id)
    {
        var variants = fields.PublishedVariants?.Select(item => item with { InboundIds = [id] }).ToArray();
        return fields with { PublishedVariants = variants };
    }

    internal static bool Matches(XrayInterfaceSnapshot current, XrayInterfaceFields fields) =>
        current.Fields.PublishedHost == fields.PublishedHost
        && current.Fields.PublishedPort == fields.PublishedPort
        && XrayInterfaceBuilder.Matches(current, fields);

    private static bool HasVariantConflict(NativeXrayState state, XrayInterfaceFields fields, int? id)
    {
        if (fields.PublishedVariants is not { Length: > 0 } variants)
        {
            return false;
        }

        var ids = variants.Select(variant => variant.Id).ToHashSet(StringComparer.Ordinal);
        return state.Inbounds.Any(item => item.Id != id
            && item.Fields.PublishedVariants?.Any(other => ids.Contains(other.Id)) == true);
    }

    private static void CheckPort(NativeXrayState state, XrayInterfaceFields fields, int? id)
    {
        if (state.Inbounds.Any(item => item.Id != id && item.Enabled && item.Fields.Port == fields.Port
            && XrayInterfaceBuilder.Overlaps(item.Fields.Listen, fields.Listen)))
        {
            throw new XrayFailure("xray-port-conflict");
        }
    }

    private static XrayInbound Inbound(NativeXrayInbound row) =>
        new(row.Id, row.Tag, row.Fields.Name, row.Fields.Protocol, row.Fields.Listen, row.Fields.Port, row.Enabled, true);

    internal static XrayInterfaceSnapshot Snapshot(NativeXrayState state, NativeXrayInbound row)
    {
        var inbound = Inbound(row);
        var config = XrayInterfaceBuilder.Create(Guid.Empty, row.Fields);
        var settings = NativeXrayClients.Settings(state, row.Id);
        var data = NativeXrayClients.Data(state, row);
        var content = new { row, settings };
        var payload = JsonSerializer.Serialize(content);
        var revision = ConfigDraftStore.PayloadRevision(payload);
        var fields = row.Fields with { PrivateKey = null };
        var hasKey = row.Fields.PrivateKey is not null;
        var members = state.Clients.Where(client => client.InboundIds.Contains(row.Id)).ToList();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var active = members.Count(client => NativeXrayClients.IsActive(client, now));
        return new XrayInterfaceSnapshot(inbound, revision, fields, true, hasKey, members.Count, active,
            data, settings, config.StreamSettings, config.Sniffing);
    }
}
