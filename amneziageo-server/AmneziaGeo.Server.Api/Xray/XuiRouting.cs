using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayRouteTemplate(
    string PanelId,
    bool SharedNetwork,
    JsonObject Document,
    string TestUrl,
    bool SharedRules);

internal sealed record XrayRouteQuestion(string Tag, string Host, bool IsAddress, int Port, string Network, string Email);
internal sealed record XrayRouteResult(bool Matched, string Outbound, string[] Balancers);

internal interface IXrayRouting
{
    Task<XrayRouteTemplate> ReadAsync(CancellationToken ct);
    Task ReplaceAsync(XrayRouteTemplate current, XrayRouteChange change, string? probeInbound, CancellationToken ct);
    Task<XrayRouteResult> TestAsync(string panelId, XrayRouteQuestion question, CancellationToken ct);
}

internal sealed class XuiRouting : IXrayRouting
{
    private readonly XuiConnection _connection;
    private readonly ILogger<XuiRouting> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XuiRouting(XuiConnection connection, ILogger<XuiRouting> logger)
    {
        _connection = connection;
        _logger = logger;
    }

    public async Task<XrayRouteTemplate> ReadAsync(CancellationToken ct)
    {
        var session = await OpenAsync(ct).ConfigureAwait(false);
        var template = await ReadTemplateAsync(session, ct).ConfigureAwait(false);
        var shared = await session.Api.GetAsync("xray/masterRouting", ct).ConfigureAwait(false);
        return template with { SharedRules = shared.ValueKind == JsonValueKind.Array && shared.GetArrayLength() > 0 };
    }

    public async Task<XrayRouteResult> TestAsync(string panelId, XrayRouteQuestion question, CancellationToken ct)
    {
        var session = await OpenAsync(ct).ConfigureAwait(false);
        VerifyPanel(session, panelId);
        return await TestAsync(session, question, ct).ConfigureAwait(false);
    }

    public async Task ReplaceAsync(
        XrayRouteTemplate current,
        XrayRouteChange change,
        string? probeInbound,
        CancellationToken ct)
    {
        await _connection.WriteGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var session = await OpenAsync(ct).ConfigureAwait(false);
            VerifyPanel(session, current.PanelId);
            var before = await ReadTemplateAsync(session, ct).ConfigureAwait(false);
            if (!JsonNode.DeepEquals(current.Document, before.Document) || current.TestUrl != before.TestUrl)
            {
                throw new XrayFailure("xray-routing-revision");
            }
            if (session.CoreState != "running")
            {
                throw new XrayFailure("xray-routing-core");
            }

            var probe = change.Probe.Length > 0 && probeInbound is not null
                ? new XrayRouteQuestion(probeInbound, change.Probe, false, 443, "tcp", string.Empty)
                : null;
            if (JsonNode.DeepEquals(before.Document, change.Template))
            {
                await VerifyCoreAsync(session, probe, ct).ConfigureAwait(false);
                return;
            }

            ct.ThrowIfCancellationRequested();
            using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            var token = finish.Token;
            try
            {
                await SaveAsync(session, change.Template, before.TestUrl, token).ConfigureAwait(false);
                var stored = await ReadTemplateAsync(session, token).ConfigureAwait(false);
                if (!JsonNode.DeepEquals(stored.Document, change.Template))
                {
                    throw new XrayFailure("xray-routing-revision");
                }
                await VerifyCoreAsync(session, probe, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is XrayFailure or OperationCanceledException)
            {
                _logger.LogWarning(ex, "3X-UI did not confirm the routing revision");
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                await RecoverAsync(session, before, change.Template, recovery.Token).ConfigureAwait(false);
                if (ex is XrayFailure { Code: "xray-forbidden" })
                {
                    throw;
                }
                throw new XrayFailure("xray-routing-unconfirmed");
            }
        }
        finally
        {
            _connection.WriteGate.Release();
        }
    }

    private async Task RecoverAsync(
        XuiSession session,
        XrayRouteTemplate before,
        JsonObject attempted,
        CancellationToken ct)
    {
        try
        {
            var stored = await ReadTemplateAsync(session, ct).ConfigureAwait(false);
            if (stored.TestUrl != before.TestUrl)
            {
                throw new XrayFailure("xray-routing-revision");
            }
            if (JsonNode.DeepEquals(stored.Document, before.Document))
            {
                return;
            }
            if (!JsonNode.DeepEquals(stored.Document, attempted))
            {
                throw new XrayFailure("xray-routing-revision");
            }

            await SaveAsync(session, before.Document, before.TestUrl, ct).ConfigureAwait(false);
            var restored = await ReadTemplateAsync(session, ct).ConfigureAwait(false);
            if (!JsonNode.DeepEquals(restored.Document, before.Document))
            {
                throw new XrayFailure("xray-routing-revision");
            }
        }
        catch (Exception ex) when (ex is XrayFailure or OperationCanceledException)
        {
            _logger.LogError(ex, "Could not verify the restored 3X-UI routing template");
            throw new XrayFailure("xray-routing-recovery");
        }
    }

    private async Task<XuiSession> OpenAsync(CancellationToken ct)
    {
        var session = await _connection.OpenAsync(ct).ConfigureAwait(false);
        return session.TestedVersion ? session : throw new XrayFailure("xray-version");
    }

    private static void VerifyPanel(XuiSession session, string panelId)
    {
        if (session.PanelId != panelId)
        {
            throw new XrayFailure("xray-panel-changed");
        }
    }

    private async Task<XrayRouteTemplate> ReadTemplateAsync(XuiSession session, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>();
        var answer = await session.Api.PostFormAsync("xray/", fields, ct).ConfigureAwait(false);
        var address = new Uri(session.Api.Address);
        try
        {
            var raw = answer.ValueKind == JsonValueKind.String ? answer.GetString()! : answer.GetRawText();
            var envelope = JsonNode.Parse(raw) as JsonObject ?? throw new XrayFailure("xray-response");
            var url = XrayRouteBuilder.Property(envelope, "outboundTestUrl");
            var template = envelope["xraySetting"];
            var document = template as JsonObject;
            if (template is JsonValue field && field.TryGetValue<string>(out var json))
            {
                document = JsonNode.Parse(json) as JsonObject;
            }
            if (document is null)
            {
                throw new XrayFailure("xray-response");
            }
            return new XrayRouteTemplate(session.PanelId, address.IsLoopback, document, url, false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "3X-UI returned an invalid routing template");
            throw new XrayFailure("xray-response");
        }
    }

    private static async Task SaveAsync(XuiSession session, JsonObject document, string url, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["xraySetting"] = document.ToJsonString(),
            ["outboundTestUrl"] = url,
        };
        await session.Api.PostFormAsync("xray/update", fields, ct).ConfigureAwait(false);
    }

    private async Task VerifyCoreAsync(XuiSession session, XrayRouteQuestion? probe, CancellationToken ct)
    {
        if (probe is null)
        {
            return;
        }
        for (var attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                var result = await TestAsync(session, probe, ct).ConfigureAwait(false);
                if (result.Matched && result.Outbound == XrayRouteBuilder.Block)
                {
                    return;
                }
            }
            catch (XrayFailure ex) when (ex.Code == "xray-rejected" && attempt < 3)
            {
                _logger.LogDebug(ex, "Waiting for the 3X-UI routing service");
            }
            if (attempt < 3)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        throw new XrayFailure("xray-routing-unconfirmed");
    }

    private static async Task<XrayRouteResult> TestAsync(
        XuiSession session,
        XrayRouteQuestion question,
        CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["inboundTag"] = question.Tag,
            [question.IsAddress ? "ip" : "domain"] = question.Host,
            ["port"] = question.Port.ToString(CultureInfo.InvariantCulture),
            ["network"] = question.Network,
            ["email"] = question.Email,
        };
        var reply = await session.Api.PostFormAsync("xray/routeTest", fields, ct).ConfigureAwait(false);
        var matched = XuiJson.Field(reply, "matched");
        if (matched.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new XrayFailure("xray-response");
        }
        var outbound = XuiJson.String(reply, "outboundTag");
        var tags = XuiJson.Field(reply, "groupTags");
        var groups = tags.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? []
            : XuiJson.List(tags).Select(group => group.GetString()!).ToArray();
        var found = matched.GetBoolean();
        return new XrayRouteResult(found, outbound, groups);
    }
}
