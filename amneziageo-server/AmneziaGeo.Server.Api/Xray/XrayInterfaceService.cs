using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayInterfaceGate
{
    internal SemaphoreSlim Writes { get; } = new(1, 1);
}

internal sealed class XrayInterfaceService
{
    private readonly AppDbContext _db;
    private readonly IXrayInterfaceReader _reader;
    private readonly IXrayInterfaceWriter _writer;
    private readonly SemaphoreSlim _writes;
    private readonly IDataProtector _protector;
    private readonly ILogger<XrayInterfaceService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayInterfaceService(
        AppDbContext db,
        IXrayInterfaceReader reader,
        IXrayInterfaceWriter writer,
        XrayInterfaceGate gate,
        IDataProtectionProvider protection,
        ILogger<XrayInterfaceService> logger)
    {
        _db = db;
        _reader = reader;
        _writer = writer;
        _writes = gate.Writes;
        _protector = protection.CreateProtector("AmneziaGeo.Xray.InterfaceOperation.v1");
        _logger = logger;
    }

    public async Task<XrayInterfaceList> ListAsync(bool manager, CancellationToken ct)
    {
        var bindings = await _db.XrayInterfaces.AsNoTracking().OrderBy(one => one.Name).ToListAsync(ct).ConfigureAwait(false);
        var inventory = default(XrayInterfaceInventory);
        var problem = default(string);
        if (manager || bindings.Count > 0)
        {
            try
            {
                inventory = await _reader.ReadInterfacesAsync(manager, ct).ConfigureAwait(false);
            }
            catch (XrayFailure ex)
            {
                problem = ex.Code;
            }
        }

        var observed = inventory?.Inbounds.ToDictionary(row => row.Inbound.Id);
        var items = bindings.Select(binding =>
        {
            var samePanel = inventory?.PanelId == binding.PanelId;
            var found = samePanel && binding.InboundId is { } id && observed!.TryGetValue(id, out var row)
                && row.Inbound.Tag == binding.Tag ? row : null;
            return View(binding, found, manager, inventory?.CanManage == true);
        });
        var known = bindings.Where(one => one.PanelId == inventory?.PanelId).ToArray();
        var available = manager && inventory is not null
            ? inventory.Inbounds.Where(row => known.All(one => one.InboundId != row.Inbound.Id && one.Tag != row.Inbound.Tag))
                .Select(row => View(null, row, true, inventory.CanManage)).ToArray()
            : [];

        return new XrayInterfaceList(manager ? inventory?.PanelId : null, manager ? inventory?.Address : null,
            inventory?.CoreState, manager ? problem : null, inventory?.CanCreate == true, [.. items], available);
    }

    public async Task<XrayInterfacePreview> PreviewAsync(XrayInterfaceRequest request, CancellationToken ct)
    {
        var review = await ReviewAsync(request, ct).ConfigureAwait(false);
        return review.Preview;
    }

    public async Task<XrayInterfaceResult> ApplyAsync(XrayInterfaceRequest request, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var review = await ReviewAsync(request, ct).ConfigureAwait(false);
            if (review.Preview.Blocked is { } blocked)
            {
                throw new XrayFailure(blocked);
            }
            if (review.Preview.Revision != request.Revision)
            {
                throw new XrayFailure("xray-revision");
            }

            var operation = review.Operation;
            var binding = review.Binding;
            switch (operation.Action)
            {
                case "create" when binding is not null:
                    return new XrayInterfaceResult("recorded", null, binding.Id);
                case "attach":
                    var adopted = Observe(operation, review.Inbound!.Inbound);
                    _db.XrayInterfaces.Add(adopted);
                    break;
                case "manage":
                    binding!.Managed = true;
                    break;
                case "detach":
                    _db.XrayInterfaces.Remove(binding!);
                    break;
                case "edit" when review.Preview.Changes.Length == 0
                    || !_reader.OwnsInbounds && review.Preview.Changes.All(one => one == "publication"):
                    Publication(binding!, operation.Fields!);
                    break;
                default:
                    return await StartAsync(review, ct).ConfigureAwait(false);
            }

            await _db.SaveChangesAsync(ct).ConfigureAwait(false);
            return new XrayInterfaceResult("saved", null, request.Id);
        }
        finally
        {
            _writes.Release();
        }
    }

    public async Task<XrayInterfaceResult> RetryAsync(Guid id, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var binding = await FindAsync(id, ct).ConfigureAwait(false);
            if (binding?.PendingOperation is not { } pending)
            {
                throw new XrayFailure("xray-no-pending");
            }

            var operation = ReadOperation(pending);
            return await FinishAsync(binding, operation, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    private async Task<XrayInterfaceResult> StartAsync(Review review, CancellationToken ct)
    {
        var operation = review.Operation;
        var binding = review.Binding;
        if (operation.Action == "create")
        {
            var fields = XrayInterfaceBuilder.WithGeneratedKey(operation.Fields!);
            operation = operation with { Fields = fields };
            binding = new XrayInterfaceEntity
            {
                Id = operation.Id, PanelId = operation.PanelId, Tag = operation.Tag,
                Name = fields.Name, Managed = true, CreatedHere = true
            };
        }

        var handle = binding!;
        if (_writer is IXrayInterfaceCommitter)
        {
            return await FinishAsync(handle, operation, false, ct).ConfigureAwait(false);
        }

        if (operation.Action == "create")
        {
            _db.XrayInterfaces.Add(handle);
        }
        var payload = JsonSerializer.Serialize(operation);
        handle.PendingOperation = _protector.Protect(payload);
        handle.OperationError = null;
        await _db.SaveChangesAsync(ct).ConfigureAwait(false);
        return await FinishAsync(handle, operation, false, ct).ConfigureAwait(false);
    }

    private async Task<XrayInterfaceResult> FinishAsync(
        XrayInterfaceEntity binding,
        XrayOperation operation,
        bool resuming,
        CancellationToken ct)
    {
        var result = _writer is IXrayInterfaceCommitter local
            ? await local.CommitInterfaceAsync(operation, Stage, ct).ConfigureAwait(false)
            : await _writer.ApplyInterfaceAsync(operation, ct).ConfigureAwait(false);
        if (_writer is IXrayInterfaceCommitter)
        {
            if (result.State == XrayChangeState.Recorded)
            {
                _db.Entry(binding).State = EntityState.Detached;
                return new XrayInterfaceResult("recorded", null, binding.Id);
            }
            if (!resuming)
            {
                throw new XrayFailure(result.Code ?? "xray-rejected");
            }
        }
        if (result.State == XrayChangeState.Unknown || resuming && result.State == XrayChangeState.Rejected
            && result.Code is not ("xray-rejected" or "xray-port-conflict" or "xray-fallbacks" or "xray-in-use"))
        {
            binding.OperationError = result.Code ?? "xray-not-confirmed";
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            return new XrayInterfaceResult("pending", binding.OperationError, binding.Id);
        }

        binding.PendingOperation = null;
        binding.OperationError = null;
        if (result.State != XrayChangeState.Recorded)
        {
            if (binding.InboundId is null)
            {
                _db.XrayInterfaces.Remove(binding);
            }
            await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
            throw new XrayFailure(result.Code ?? "xray-rejected");
        }

        Complete(_db, binding, operation, result.Value);
        await _db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        return new XrayInterfaceResult("recorded", null, binding.Id);

        void Stage(AppDbContext db, XrayInbound? inbound)
        {
            var copy = (XrayInterfaceEntity)_db.Entry(binding).CurrentValues.ToObject();
            if (operation.Action == "create" && !resuming)
            {
                db.XrayInterfaces.Add(copy);
            }
            else
            {
                db.XrayInterfaces.Attach(copy);
            }
            Complete(db, copy, operation, inbound);
        }
    }

    private static void Complete(
        AppDbContext db,
        XrayInterfaceEntity binding,
        XrayOperation operation,
        XrayInbound? inbound)
    {
        if (operation.Action == "delete")
        {
            db.XrayInterfaces.Remove(binding);
            return;
        }
        if (inbound is null)
        {
            throw new XrayFailure("xray-inbound-missing");
        }

        binding.PendingOperation = null;
        binding.OperationError = null;
        binding.InboundId = inbound.Id;
        binding.Tag = inbound.Tag;
        binding.Name = inbound.Remark;
        if (operation.Fields is { } fields)
        {
            Publication(binding, fields);
        }
    }

    private async Task<Review> ReviewAsync(XrayInterfaceRequest request, CancellationToken ct)
    {
        if (request.Id == Guid.Empty || request.Action is not ("create" or "attach" or "manage" or "edit" or "switch" or "detach" or "delete"))
        {
            throw new XrayFailure("xray-inbound-request");
        }

        if (_reader.OwnsInbounds && request.Action is "attach" or "manage")
        {
            throw new XrayFailure("xray-inbound-request");
        }

        var binding = await FindAsync(request.Id, ct).ConfigureAwait(false);
        if (binding?.PendingOperation is not null)
        {
            throw new XrayFailure("xray-operation-pending");
        }

        if (request.Action is "create" or "attach")
        {
            var replay = _writer is IXrayInterfaceCommitter && request.Action == "create" && request.Revision is not null
                && binding is { Managed: true, CreatedHere: true, InboundId: not null } && binding.PanelId == request.PanelId;
            if (binding is not null && !replay || string.IsNullOrWhiteSpace(request.PanelId))
            {
                throw new XrayFailure("xray-identity-conflict");
            }
        }
        else if (binding is null)
        {
            throw new XrayFailure("xray-inbound-missing");
        }
        else if (request.PanelId != binding.PanelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }

        if (request.Action is "detach" or "delete")
        {
            var attached = await _db.XrayConfigurations.AnyAsync(one => one.InterfaceId == request.Id, ct).ConfigureAwait(false);
            if (attached)
            {
                throw new XrayFailure("xray-in-use");
            }
        }

        if (request.Action == "detach")
        {
            if (_reader.OwnsInbounds && await _reader.IsCurrentAsync(request.PanelId, ct).ConfigureAwait(false))
            {
                throw new XrayFailure("xray-inbound-request");
            }
            var detached = new XrayOperation(request.Id, "detach", binding!.PanelId, binding.InboundId, binding.Tag, null, null, null);
            return ReviewOf(detached, binding, null, ["binding"], new XrayDependencies(false, false, false), null);
        }

        var inventory = await _reader.ReadInterfacesAsync(true, ct).ConfigureAwait(false);
        if (inventory.PanelId != request.PanelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }

        var fields = default(XrayInterfaceFields);
        var inbound = default(XrayInterfaceSnapshot);
        var changes = Array.Empty<string>();
        var dependencies = new XrayDependencies(false, false, false);
        var blocked = default(string);
        var tag = "ag-" + request.Id.ToString("N");
        if (request.Action == "create")
        {
            if (!inventory.CanCreate)
            {
                throw new XrayFailure("xray-version");
            }
            var input = request.Fields ?? throw new XrayFailure("xray-fields");
            fields = XrayInterfaceBuilder.Validate(input, true, false);
            if (_reader.OwnsInbounds)
            {
                fields = NativeXrayInboundOptions.Validate(fields, null);
            }
            if (binding is not null)
            {
                var existing = inventory.Inbounds.SingleOrDefault(item =>
                    item.Inbound.Id == binding.InboundId && item.Inbound.Tag == tag && binding.Tag == tag);
                if (existing is null)
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
                var expected = NativeXrayInbounds.ForInbound(fields, existing.Inbound.Id);
                if (!NativeXrayInbounds.Matches(existing, expected))
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
            }
            XrayInterfaceBuilder.CheckPort(inventory, fields.Listen, fields.Port, binding?.InboundId);
            changes = ["binding", "listen", "transport", "reality", "publication"];
        }
        else
        {
            var inboundId = binding?.InboundId ?? request.InboundId;
            inbound = inventory.Inbounds.SingleOrDefault(one => one.Inbound.Id == inboundId)
                ?? throw new XrayFailure("xray-inbound-missing");
            if (request.OriginalRevision != inbound.Revision)
            {
                throw new XrayFailure("xray-revision");
            }
            tag = inbound.Inbound.Tag;
            if (binding is not null && tag != binding.Tag)
            {
                throw new XrayFailure("xray-identity-conflict");
            }

            if (request.Action == "attach")
            {
                var already = await _db.XrayInterfaces.AnyAsync(one => one.PanelId == request.PanelId
                    && (one.InboundId == inboundId || one.Tag == tag), ct).ConfigureAwait(false);
                if (already)
                {
                    throw new XrayFailure("xray-identity-conflict");
                }
                changes = ["binding"];
            }
            else
            {
                var impact = await ReviewManagedAsync(request, binding!, inventory, inbound, ct).ConfigureAwait(false);
                fields = impact.Fields;
                changes = impact.Changes;
                dependencies = impact.Dependencies;
                blocked = impact.Blocked;
            }
        }

        var operation = new XrayOperation(request.Id, request.Action, inventory.PanelId, inbound?.Inbound.Id,
            tag, inbound?.Revision, fields, request.Enabled);
        return ReviewOf(operation, binding, inbound, changes, dependencies, blocked);
    }

    private async Task<ManagedReview> ReviewManagedAsync(
        XrayInterfaceRequest request,
        XrayInterfaceEntity binding,
        XrayInterfaceInventory inventory,
        XrayInterfaceSnapshot inbound,
        CancellationToken ct)
    {
        if (!inventory.CanManage || !inbound.Editable)
        {
            throw new XrayFailure("xray-read-only");
        }
        if (request.Action == "manage")
        {
            return new ManagedReview(null, ["management"], new XrayDependencies(false, false, false), null);
        }
        if (!binding.Managed)
        {
            throw new XrayFailure("xray-read-only");
        }

        var fields = default(XrayInterfaceFields);
        var changes = new[] { request.Action == "switch" ? "state" : "binding" };
        var addressChanged = false;
        if (request.Action == "edit")
        {
            var input = request.Fields ?? throw new XrayFailure("xray-fields");
            fields = XrayInterfaceBuilder.Validate(input, false, inbound.HasPrivateKey, inbound.Fields);
            if (_reader.OwnsInbounds)
            {
                fields = NativeXrayInboundOptions.Validate(fields, inbound);
            }
            var baseline = _reader.OwnsInbounds ? inbound.Fields : WithPublication(inbound.Fields, binding);
            changes = XrayInterfaceBuilder.Changes(baseline, fields);
            addressChanged = changes.Contains("listen");
            if (!XrayInterfaceBuilder.PreservesTag(inbound, fields))
            {
                throw new XrayFailure("xray-auto-tag");
            }
        }
        if (request.Action == "switch" && request.Enabled is null)
        {
            throw new XrayFailure("xray-inbound-request");
        }
        if (request.Action == "delete" && !binding.CreatedHere)
        {
            throw new XrayFailure("xray-read-only");
        }
        if (addressChanged || request.Action == "switch" && request.Enabled == true)
        {
            var listen = fields?.Listen ?? inbound.Inbound.Listen;
            var port = fields?.Port ?? inbound.Inbound.Port;
            XrayInterfaceBuilder.CheckPort(inventory, listen, port, inbound.Inbound.Id);
        }

        var dependencies = XrayInterfaceBuilder.ChecksDependencies(request.Action, request.Enabled, addressChanged)
            ? await _reader.ReadDependenciesAsync(inventory, inbound, ct).ConfigureAwait(false)
            : new XrayDependencies(false, false, false);
        var blocked = XrayInterfaceBuilder.DependencyBlock(request.Action, inbound, dependencies);
        return new ManagedReview(fields, changes, dependencies, blocked);
    }

    private static Review ReviewOf(
        XrayOperation operation,
        XrayInterfaceEntity? binding,
        XrayInterfaceSnapshot? inbound,
        string[] changes,
        XrayDependencies dependencies,
        string? blocked)
    {
        var local = binding is null || operation.Action == "create"
            ? null : new { binding.Managed, binding.CreatedHere, binding.PublishedHost, binding.PublishedPort };
        var payload = JsonSerializer.Serialize(new { operation, local, dependencies });
        var revision = ConfigDraftStore.PayloadRevision(payload);
        var name = operation.Fields?.Name ?? inbound?.Inbound.Remark ?? binding?.Name ?? string.Empty;
        var preview = new XrayInterfacePreview(revision, name, inbound?.ClientCount ?? 0, inbound?.ActiveClients ?? 0, dependencies, changes, blocked);
        return new Review(preview, operation, binding, inbound);
    }

    private XrayInterfaceView View(XrayInterfaceEntity? binding, XrayInterfaceSnapshot? snapshot, bool manager, bool admin)
    {
        var inbound = snapshot?.Inbound;
        var fields = !_reader.OwnsInbounds && binding is not null && snapshot is not null
            ? WithPublication(snapshot.Fields, binding) : snapshot?.Fields;
        var publishedHost = fields?.PublishedHost ?? binding?.PublishedHost ?? string.Empty;
        var publishedPort = fields is null ? binding?.PublishedPort : fields.PublishedPort;
        var enabled = inbound?.Enabled;
        var name = inbound?.Remark ?? binding?.Name ?? string.Empty;
        var tag = binding?.Tag ?? inbound!.Tag;
        var mode = binding is null ? "available" : binding.Managed ? "managed" : "observed";
        var editable = manager && admin && snapshot?.Editable == true;
        var pending = binding?.PendingOperation is { } value && manager ? PendingAction(value) : null;
        var stream = snapshot?.Stream ?? default;
        var network = _reader.OwnsInbounds && fields is not null ? fields.Transport : XrayJson.String(stream, "network");
        return new XrayInterfaceView(binding?.Id ?? Guid.Empty, binding?.PanelId ?? string.Empty, binding?.InboundId ?? inbound?.Id,
            tag, string.IsNullOrWhiteSpace(name) ? tag : name, mode, inbound?.Protocol, network,
            XrayJson.String(stream, "security"), inbound?.Listen, inbound?.Port, enabled, editable && binding?.Managed == true,
            editable, editable && binding is { Managed: true, CreatedHere: true }, publishedHost,
            publishedPort, manager ? snapshot?.Revision : null, manager ? fields : null, manager && snapshot?.HasPrivateKey == true,
            snapshot?.ClientCount, pending, manager ? binding?.OperationError : null);
    }

    private string PendingAction(string pending)
    {
        try
        {
            var operation = ReadOperation(pending);
            return operation.Action;
        }
        catch (XrayFailure)
        {
            return "unknown";
        }
    }

    private XrayOperation ReadOperation(string pending)
    {
        try
        {
            var payload = _protector.Unprotect(pending);
            return JsonSerializer.Deserialize<XrayOperation>(payload) ?? throw new XrayFailure("xray-operation-unreadable");
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            _logger.LogError(ex, "Could not read the pending Xray interface operation");
            throw new XrayFailure("xray-operation-unreadable");
        }
    }

    private Task<XrayInterfaceEntity?> FindAsync(Guid id, CancellationToken ct) =>
        _db.XrayInterfaces.SingleOrDefaultAsync(one => one.Id == id, ct);

    private static XrayInterfaceFields WithPublication(XrayInterfaceFields fields, XrayInterfaceEntity binding) =>
        fields with { PublishedHost = binding.PublishedHost, PublishedPort = binding.PublishedPort };

    private static void Publication(XrayInterfaceEntity binding, XrayInterfaceFields fields)
    {
        binding.PublishedHost = fields.PublishedHost;
        binding.PublishedPort = fields.PublishedPort;
    }

    private static XrayInterfaceEntity Observe(XrayOperation operation, XrayInbound inbound) => new()
    {
        Id = operation.Id, PanelId = operation.PanelId, InboundId = inbound.Id,
        Tag = inbound.Tag, Name = inbound.Remark
    };

    private sealed record Review(
        XrayInterfacePreview Preview,
        XrayOperation Operation,
        XrayInterfaceEntity? Binding,
        XrayInterfaceSnapshot? Inbound);

    private sealed record ManagedReview(
        XrayInterfaceFields? Fields,
        string[] Changes,
        XrayDependencies Dependencies,
        string? Blocked);
}
