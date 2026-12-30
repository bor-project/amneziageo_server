using System.Net;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayRouteTemplate(string PanelId, JsonObject Document, bool RoutingEnabled);
internal sealed record XrayRouteQuestion(
    string Tag,
    string Host,
    bool IsAddress,
    int Port,
    string Network,
    string Email,
    int SourcePort = 0)
{
    internal string? Domain { get; init; }
    internal bool OutboundOnly { get; init; }
}
internal sealed record XrayRouteResult(bool Matched, string Outbound, string[] Balancers)
{
    internal IReadOnlyList<IPAddress> Addresses { get; init; } = [];
}

internal interface IXrayRouting
{
    Task<XrayRouteTemplate> ReadAsync(CancellationToken ct);
    Task ReplaceAsync(
        XrayRouteTemplate current,
        XrayRouteChange change,
        bool enabled,
        string? probeInbound,
        CancellationToken ct);
    Task<XrayRouteResult> TestAsync(string panelId, XrayRouteQuestion question, CancellationToken ct);
}

internal sealed class NativeXrayRouting : IXrayRouting
{
    private readonly NativeXrayRuntime _runtime;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXrayRouting(NativeXrayRuntime runtime)
    {
        _runtime = runtime;
    }

    public async Task<XrayRouteTemplate> ReadAsync(CancellationToken ct)
    {
        var state = await _runtime.ReadAsync(ct).ConfigureAwait(false);
        return new XrayRouteTemplate(state.PanelId, state.Template, state.RoutingEnabled);
    }

    public async Task ReplaceAsync(
        XrayRouteTemplate current,
        XrayRouteChange change,
        bool enabled,
        string? probeInbound,
        CancellationToken ct)
    {
        var probe = change.Probe.Length > 0 && probeInbound is not null
            ? new XrayRouteQuestion(probeInbound, change.Probe, false, 443, "tcp", string.Empty)
            : null;
        var result = await _runtime.ChangeAsync<XrayRouteChange>(state =>
        {
            if (state.PanelId != current.PanelId || state.RoutingEnabled != current.RoutingEnabled
                || !JsonNode.DeepEquals(state.Template, current.Document))
            {
                throw new XrayFailure("xray-routing-revision");
            }
            state.Template = change.Template;
            state.RoutingEnabled = enabled;
            return new XrayChange<XrayRouteChange>(XrayChangeState.Recorded, change);
        }, ct, probe).ConfigureAwait(false);
        if (result.State != XrayChangeState.Recorded)
        {
            throw new XrayFailure(result.Code ?? "xray-routing-unconfirmed");
        }
    }

    public Task<XrayRouteResult> TestAsync(string panelId, XrayRouteQuestion question, CancellationToken ct) =>
        _runtime.TestAsync(panelId, question, ct);
}
