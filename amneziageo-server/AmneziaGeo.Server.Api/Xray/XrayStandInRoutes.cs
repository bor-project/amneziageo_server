using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Builds the private Xray routes for scoped DNS and restored destinations.
/// </summary>
internal sealed class XrayStandInRoutes
{
    private const string Host = "127.0.0.1";
    private const string Return = "ag-names-return";
    private readonly ConcurrentDictionary<Guid, Guid> _sources = new();
    private readonly ConcurrentDictionary<string, ReturnPath> _paths = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Guid> _tokens = [];
    private readonly int _port;
    private readonly int _returnPort;

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayStandInRoutes(int port, int returnPort)
    {
        _port = port;
        _returnPort = returnPort;
    }

    internal bool TrySource(Guid credential, out Guid id) => _sources.TryGetValue(credential, out id);

    internal Guid? Token(string exit) => _paths.TryGetValue(exit, out var path) ? path.Token : null;

    internal string Build(string body)
    {
        var document = JsonNode.Parse(body)!.AsObject();
        var outgoing = document["outbounds"]!.AsArray();
        var incoming = document["inbounds"]!.AsArray();
        var rules = document["routing"]!["rules"]!.AsArray();
        var exits = outgoing.OfType<JsonObject>().Select(value => XrayRouteBuilder.Property(value, "tag")).ToArray();
        var registered = false;
        foreach (var rule in rules.OfType<JsonObject>())
        {
            var name = XrayRouteBuilder.Property(rule, "ruleTag");
            if (!name.StartsWith(XrayStandIns.Marker, StringComparison.Ordinal))
            {
                continue;
            }

            var key = name[XrayStandIns.Marker.Length..];
            if (!Guid.TryParseExact(key, "N", out var id))
            {
                throw new XrayFailure("xray-settings");
            }
            if (!_tokens.TryGetValue(id, out var credential))
            {
                credential = Guid.NewGuid();
                _tokens.Add(id, credential);
                _sources[credential] = id;
            }
            var tag = "ag-names-" + key;
            var outbound = new JsonObject
            {
                ["tag"] = tag,
                ["protocol"] = "vless",
                ["settings"] = new JsonObject
                {
                    ["address"] = Host, ["port"] = _port, ["id"] = credential.ToString("D"),
                    ["encryption"] = "none", ["packetEncoding"] = "none"
                }
            };
            outgoing.Add(outbound);
            rule["outboundTag"] = tag;
            registered = true;
        }

        if (registered)
        {
            AddReturnRoutes(exits, rules, incoming);
        }
        Guard(document);
        return document.ToJsonString();
    }

    private void AddReturnRoutes(string[] exits, JsonArray rules, JsonArray incoming)
    {
        var accounts = new JsonArray();
        foreach (var exit in exits)
        {
            if (exit is "" or "api" or XrayRouteBuilder.Probe or XrayRouteBuilder.Held
                or XrayRouteBuilder.Block or XrayRouteBuilder.Dns)
            {
                continue;
            }
            var path = _paths.GetOrAdd(exit, static _ => ReturnPath.Create());
            var token = path.Token;
            var email = path.Email;
            var account = new JsonObject { ["id"] = token.ToString("D"), ["email"] = email, ["level"] = 1 };
            accounts.Add(account);
            var route = new JsonObject
            {
                ["type"] = "field", ["user"] = new JsonArray(email),
                ["inboundTag"] = new JsonArray(Return), ["outboundTag"] = exit
            };
            rules.Insert(0, route);
        }
        var inbound = new JsonObject
        {
            ["protocol"] = "vless", ["tag"] = Return, ["listen"] = Host, ["port"] = _returnPort,
            ["settings"] = new JsonObject { ["decryption"] = "none", ["clients"] = accounts }
        };
        incoming.Add(inbound);
    }

    private static void Guard(JsonObject document)
    {
        var incoming = document["inbounds"]!.AsArray();
        var sources = new JsonArray();
        foreach (var inbound in incoming)
        {
            var tag = XrayRouteBuilder.Property(inbound, "tag");
            if (tag == Return)
            {
                continue;
            }

            sources.Add(tag);
            if (inbound?["sniffing"] is JsonObject sniffing && sniffing["enabled"]?.GetValue<bool>() == true)
            {
                var excluded = sniffing["ipsExcluded"] as JsonArray ?? [];
                excluded.Add(XrayStandIns.Range);
                excluded.Add(XrayStandIns.Resolver);
                sniffing["ipsExcluded"] = excluded;
            }
        }

        var outgoing = document["outbounds"]!.AsArray();
        if (!outgoing.Any(one => XrayRouteBuilder.Property(one, "tag") == XrayRouteBuilder.Block))
        {
            var block = new JsonObject { ["action"] = "block", ["delay"] = "0" };
            var settings = new JsonObject { ["firewall"] = new JsonArray(block) };
            var deny = new JsonObject { ["protocol"] = "freedom", ["tag"] = XrayRouteBuilder.Block, ["settings"] = settings };
            outgoing.Add(deny);
        }
        var rules = document["routing"]!["rules"]!.AsArray();
        var last = 0;
        for (var index = 0; index < rules.Count; index++)
        {
            var name = XrayRouteBuilder.Property(rules[index], "ruleTag");
            if (name.StartsWith(XrayStandIns.Marker, StringComparison.Ordinal) || name == XrayRouteBuilder.Revision)
            {
                last = index + 1;
            }
        }
        var guard = new JsonObject
        {
            ["type"] = "field", ["inboundTag"] = sources,
            ["ip"] = XrayStandIns.Destinations(), ["outboundTag"] = XrayRouteBuilder.Block
        };
        rules.Insert(last, guard);
    }

    private sealed record ReturnPath(Guid Token, string Email)
    {
        internal static ReturnPath Create()
        {
            var token = Guid.NewGuid();
            var email = "ag-return-" + Guid.NewGuid().ToString("N");
            return new ReturnPath(token, email);
        }
    }
}
