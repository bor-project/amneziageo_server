using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Subscriptions;

public interface IHappRoutingSource
{
    Task<HappRouting?> ReadAsync(
        MixedRoutingSnapshot? routing,
        IReadOnlyList<string> members,
        string scope,
        Uri origin,
        CancellationToken ct);
}

public sealed record HappRouting(IReadOnlyList<HappProfile> Profiles, IReadOnlySet<string> Warnings, bool Required);

public sealed record HappProfile(
    string Name,
    string GlobalProxy,
    string LastUpdated,
    string[] ProxySites,
    string[] ProxyIp,
    string[] DirectSites,
    string[] DirectIp,
    string[] BlockSites,
    string[] BlockIp)
{
    public string DomainStrategy { get; init; } = "IPIfNonMatch";
    public string RouteOrder { get; init; } = "block-direct-proxy";
    public string FakeDNS { get; init; } = "false";
    public string? RemoteDNSType { get; init; }
    public string? RemoteDNSIP { get; init; }
    public string? Geoipurl { get; init; }
    public string? Geositeurl { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("useChunkFiles")]
    public bool? UseChunkFiles { get; init; }

    internal IEnumerable<(string Tag, string[] Domains, string[] Addresses)> Rules()
    {
        yield return ("block", BlockSites, BlockIp);
        yield return ("direct", DirectSites, DirectIp);
        yield return ("proxy", ProxySites, ProxyIp);
    }
}

internal static class HappExport
{
    internal const string TextFormat = "happ";
    internal const string JsonFormat = "happ-json";
    private const int MaxBodyBytes = 2 * 1024 * 1024;
    private const int MaxHeaderBytes = 4096;
    private static readonly JsonSerializerOptions Wire = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    internal sealed record Feed(string Body, string? RoutingHeader, string[] Warnings);

    internal static bool Recognizes(string format) => format is TextFormat or JsonFormat;

    internal static Feed? Render(IEnumerable<string> links, HappRouting? routing, bool json, bool activate)
    {
        var warnings = new SortedSet<string>(StringComparer.Ordinal);
        if (routing is not null)
        {
            warnings.UnionWith(routing.Warnings);
        }
        var profiles = routing?.Profiles ?? [];
        if (routing is { Required: true } && (!json || profiles.Count != 1
            || warnings.Any(warning => warning != "read-only-preset")))
        {
            return null;
        }

        var nodes = links.Distinct(StringComparer.Ordinal).ToArray();
        if (nodes.Length == 0)
        {
            return null;
        }

        var body = default(string);
        var header = default(string);
        if (json)
        {
            var profile = profiles.FirstOrDefault();
            body = Json(nodes, profile);
            if (profiles.Count > 1)
            {
                warnings.Add("json-single-profile");
            }

            if (profile is not null)
            {
                var metadata = profile with
                {
                    ProxySites = [], ProxyIp = [], DirectSites = [], DirectIp = [], BlockSites = [], BlockIp = [],
                    UseChunkFiles = false,
                };
                var value = Link(metadata, activate);
                if (value.Length > MaxHeaderBytes)
                {
                    return null;
                }

                header = value;
            }
        }
        else
        {
            var lines = profiles.Select((profile, index) => Link(profile, activate && index == 0));
            body = string.Join('\n', nodes.Concat(lines));
        }

        if (body is null || Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
        {
            return null;
        }

        return new Feed(body, header, [.. warnings]);
    }

    private static string Link(HappProfile profile, bool activate)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profile, Wire);
        var payload = Convert.ToBase64String(bytes);
        var action = activate ? "onadd" : "add";
        return $"happ://routing/{action}/{payload}";
    }

    private static string? Json(string[] nodes, HappProfile? profile)
    {
        var content = XrayProfileExport.Render(nodes, "xray-json");
        if (content is null || profile is null)
        {
            return content;
        }

        var documents = JsonNode.Parse(content)!.AsArray();
        foreach (var item in documents.OfType<JsonObject>())
        {
            var outbounds = item["outbounds"]!.AsArray();
            outbounds.Add(new JsonObject { ["protocol"] = "freedom", ["tag"] = "direct" });
            outbounds.Add(new JsonObject { ["protocol"] = "blackhole", ["tag"] = "block" });
            var rules = new JsonArray();
            foreach (var (tag, domains, addresses) in profile.Rules())
            {
                AddRule(rules, tag, "domain", domains);
                AddRule(rules, tag, "ip", addresses);
            }

            var fallback = profile.GlobalProxy == "true" ? "proxy" : "direct";
            rules.Add(new JsonObject { ["type"] = "field", ["network"] = "tcp,udp", ["outboundTag"] = fallback });
            item["routing"] = new JsonObject { ["domainStrategy"] = profile.DomainStrategy, ["rules"] = rules };
            if (profile.RemoteDNSIP is { } dns)
            {
                var servers = new JsonArray(JsonValue.Create(dns));
                item["dns"] = new JsonObject { ["servers"] = servers };
            }
        }

        return documents.ToJsonString();
    }

    private static void AddRule(JsonArray rules, string tag, string field, string[] values)
    {
        if (values.Length > 0)
        {
            var matches = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            rules.Add(new JsonObject { ["type"] = "field", [field] = matches, ["outboundTag"] = tag });
        }
    }
}
