using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayRuleUpdater
{
    Task ReplaceRulesAsync(string document, CancellationToken ct);
}

internal sealed record NativeXrayRuleUpdate(
    IXrayRuleUpdater Updater,
    string Next,
    string Previous,
    XrayRouteQuestion PreviousProbe)
{
    internal static NativeXrayRuleUpdate? Prepare(
        IXrayCoreProcess core,
        string? before,
        string? after,
        XrayRouteQuestion? probe)
    {
        if (core is not IXrayRuleUpdater updater || !core.Running
            || before is null || after is null || before == after || probe is null)
        {
            return null;
        }

        var current = JsonNode.Parse(before);
        var candidate = JsonNode.Parse(after);
        if (current?["routing"] is not JsonObject previous || candidate?["routing"] is not JsonObject next
            || previous["rules"] is not JsonArray rules)
        {
            return null;
        }

        var revision = rules.FirstOrDefault(item =>
            XrayRouteBuilder.Property(item, "ruleTag") == XrayRouteBuilder.Revision);
        if (XrayRouteBuilder.Property(revision, "outboundTag") != XrayRouteBuilder.Probe
            || revision?["domain"] is not JsonArray { Count: 1 } domains
            || domains[0] is not JsonValue domain || !domain.TryGetValue<string>(out var value)
            || !value.StartsWith("full:", StringComparison.Ordinal))
        {
            return null;
        }

        var nextDocument = Extract(next);
        var previousDocument = Extract(previous);
        if (!JsonNode.DeepEquals(current, candidate))
        {
            return null;
        }

        var previousProbe = probe with { Host = value[5..] };
        return new NativeXrayRuleUpdate(updater, nextDocument, previousDocument, previousProbe);
    }

    private static string Extract(JsonObject routing)
    {
        var document = new { routing };
        var json = JsonSerializer.Serialize(document);
        routing.Remove("rules");
        routing.Remove("balancers");
        return json;
    }
}
