using System.Text.Json;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XuiSession(XuiApi Api, string PanelId, string PanelVersion, string CoreVersion, string CoreState)
{
    internal bool TestedVersion => PanelVersion == "3.13.0";
}

internal sealed class XuiConnection : IXrayRuntime
{
    private readonly XuiSettings _settings;
    private readonly IHttpClientFactory _factory;
    internal SemaphoreSlim WriteGate { get; } = new(1, 1);

    /// <summary>
    /// ctor
    /// </summary>
    public XuiConnection(XuiSettings settings, IHttpClientFactory factory)
    {
        _settings = settings;
        _factory = factory;
    }

    public async Task<XuiSettingsView> ReadSettingsAsync(CancellationToken ct)
    {
        var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
        return new XuiSettingsView(current?.Url, current is not null, current?.SharedNetwork ?? false);
    }

    public async Task<XrayStatus> SaveAsync(XuiSettingsRequest request, CancellationToken ct)
    {
        var address = XuiSettings.Address(request.Url);
        if (request.SharedNetwork && !address.IsLoopback)
        {
            throw new XrayFailure("xray-routing-loopback");
        }
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
            var sameAddress = current?.Url == address.AbsoluteUri;
            var usingSavedToken = sameAddress && string.IsNullOrEmpty(request.Token);
            var token = usingSavedToken ? _settings.ReadToken(current!) : XuiSettings.CheckToken(request.Token);
            var session = await OpenAsync(address, token, usingSavedToken ? current!.PanelId : null, ct).ConfigureAwait(false);
            if (current is { RoutingEnabled: true } &&
                (current.PanelId != session.PanelId || current.Url != address.AbsoluteUri || current.SharedNetwork != request.SharedNetwork))
            {
                throw new XrayFailure("xray-routing-enabled");
            }
            var result = await ObserveAsync(session, ct).ConfigureAwait(false);
            var routing = current?.PanelId == session.PanelId && current.RoutingEnabled;
            await _settings.SaveAsync(address, token, session.PanelId, ct, routing, request.SharedNetwork).ConfigureAwait(false);
            return result;
        }
        finally
        {
            WriteGate.Release();
        }
    }

    public async Task RemoveAsync(CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
            if (current is { RoutingEnabled: true })
            {
                throw new XrayFailure("xray-routing-enabled");
            }
            _settings.Delete();
        }
        finally
        {
            WriteGate.Release();
        }
    }

    internal async Task SetRoutingAsync(string panelId, bool enabled, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await _settings.ReadAsync(ct).ConfigureAwait(false);
            if (current?.PanelId != panelId)
            {
                throw new XrayFailure("xray-panel-changed");
            }
            await _settings.SetRoutingAsync(current, enabled, ct).ConfigureAwait(false);
        }
        finally
        {
            WriteGate.Release();
        }
    }

    public async Task<XrayStatus> ReadStatusAsync(CancellationToken ct)
    {
        var session = await OpenAsync(ct).ConfigureAwait(false);
        return await ObserveAsync(session, ct).ConfigureAwait(false);
    }

    internal async Task<XuiSession> OpenAsync(CancellationToken ct)
    {
        var current = await _settings.ReadAsync(ct).ConfigureAwait(false) ?? throw new XrayFailure("xray-not-configured");
        var address = XuiSettings.Address(current.Url);
        var token = _settings.ReadToken(current);
        return await OpenAsync(address, token, current.PanelId, ct).ConfigureAwait(false);
    }

    private async Task<XuiSession> OpenAsync(Uri address, string token, string? expectedPanelId, CancellationToken ct)
    {
        var api = new XuiApi(_factory, address, token);
        var json = await api.GetAsync("server/status", ct).ConfigureAwait(false);
        var panelId = XuiJson.String(json, "panelGuid");
        var panelVersion = XuiJson.String(json, "panelVersion");
        var xray = XuiJson.Field(json, "xray");
        if (panelId.Length == 0 || panelVersion.Length == 0 || xray.ValueKind != JsonValueKind.Object)
        {
            throw new XrayFailure("xray-response");
        }

        if (expectedPanelId is not null && panelId != expectedPanelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }

        var rawState = XuiJson.String(xray, "state");
        var state = rawState is "running" or "stop" or "error" ? rawState : "unknown";
        var coreVersion = XuiJson.String(xray, "version");
        return new XuiSession(api, panelId, panelVersion, coreVersion, state);
    }

    private static async Task<XrayStatus> ObserveAsync(XuiSession session, CancellationToken ct)
    {
        var api = session.Api;
        var reads = api.IsAllowedAsync("inbounds/catalog", ct);
        var hosts = api.IsAllowedAsync("hosts/list", ct);
        var summary = api.IsAllowedAsync("inbounds/summary", ct);
        var clients = api.IsAllowedAsync("clients/list/paged?page=1&pageSize=1", ct);
        await Task.WhenAll(reads, hosts, summary, clients).ConfigureAwait(false);
        var inbounds = await reads.ConfigureAwait(false);
        var clientDirectory = await clients.ConfigureAwait(false);
        var ownWrites = session.TestedVersion && inbounds;
        var adminOperations = session.TestedVersion && clientDirectory;
        var routing = session.TestedVersion && await summary.ConfigureAwait(false);
        var hostInventory = await hosts.ConfigureAwait(false);
        var capabilities = new XrayCapabilities(inbounds, hostInventory, inbounds, clientDirectory, ownWrites, adminOperations,
            ownWrites, ownWrites, adminOperations, routing);
        return new XrayStatus(session.PanelVersion, session.CoreVersion, session.CoreState, capabilities);
    }
}
