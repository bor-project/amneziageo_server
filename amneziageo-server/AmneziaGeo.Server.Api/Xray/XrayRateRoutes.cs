using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AmneziaGeo.Server.Api.Traffic;

namespace AmneziaGeo.Server.Api.Xray;

/// <summary>
/// Sends selected routes through a local speed limiter and back to the chosen exit.
/// </summary>
internal sealed class XrayRateRoutes : IDisposable
{
    private const string Return = "ag-meter-return";
    private const string Host = "127.0.0.1";
    private const string Default = "ag-meter-default";
    private readonly Dictionary<Guid, XrayRateLane> _lanes = [];
    private readonly Dictionary<(Guid Binding, string Field, string Exit), Path> _paths = [];
    private readonly Dictionary<string, Path> _lookup = [];
    private readonly int _port;
    private readonly ILogger _log;

    private sealed record Path(
        string Tag,
        string Email,
        string Credential,
        string Field,
        string Exit);

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayRateRoutes(
        IReadOnlyDictionary<Guid, ProfileRate> limits,
        ILogger log)
    {
        _log = log;
        if (limits.Count == 0)
        {
            return;
        }

        using var reserved = new TcpListener(IPAddress.Loopback, 0);
        reserved.Start();
        _port = ((IPEndPoint)reserved.LocalEndpoint).Port;
        try
        {
            foreach (var (id, rate) in limits)
            {
                _lanes[id] = new XrayRateLane(_port, rate, log);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not reserve local Xray traffic listeners");
            Dispose();
            throw;
        }
    }

    internal bool Update(IReadOnlyDictionary<Guid, ProfileRate> limits)
    {
        if (_lanes.Count != limits.Count || _lanes.Any(item => !item.Value.Running || !limits.ContainsKey(item.Key)))
        {
            return false;
        }
        foreach (var (id, rate) in limits)
        {
            _lanes[id].Set(rate);
        }
        return true;
    }

    public void Dispose()
    {
        foreach (var lane in _lanes.Values)
        {
            lane.Dispose();
        }
    }

    internal XrayRouteQuestion? ReturnProbe(XrayRouteQuestion source, XrayRouteResult result)
    {
        if (!_lookup.TryGetValue(result.Outbound, out var path))
        {
            return null;
        }
        return source with { Tag = Return, Email = path.Email };
    }

    internal string? Build(
        string? body,
        IReadOnlyList<NativeXrayClient>? clients = null)
    {
        if (body is null || _lanes.Count == 0)
        {
            return body;
        }

        var document = JsonNode.Parse(body)!.AsObject();
        var incoming = document["inbounds"]!.AsArray();
        var outgoing = document["outbounds"]!.AsArray();
        if (outgoing.Count == 0)
        {
            throw new XrayFailure("xray-settings");
        }
        var routing = document["routing"] as JsonObject ?? new JsonObject();
        if (XrayRouteBuilder.Property(routing, "script").Length > 0)
        {
            throw new XrayFailure("xray-settings");
        }
        document["routing"] = routing;
        var rules = routing["rules"] as JsonArray ?? [];
        var result = new JsonArray();
        var forward = new List<JsonObject>();
        var accounts = new JsonArray();
        var registered = new HashSet<string>();
        var paths = Profiles(incoming, clients);
        if (paths.Count == 0)
        {
            return body;
        }

        foreach (var rule in rules)
        {
            if (rule is not JsonObject fields)
            {
                throw new XrayFailure("xray-settings");
            }
            var balanced = fields["balancerTag"] is not null;
            var field = balanced ? "balancerTag" : "outboundTag";
            var target = XrayRouteBuilder.Property(rule, field);
            if (target is not ("api" or XrayRouteBuilder.Probe or XrayRouteBuilder.Held or XrayRouteBuilder.Block))
            {
                if (target.Length == 0)
                {
                    throw new XrayFailure("xray-settings");
                }
                AddLimits(fields, field, target);
            }
            var original = fields.DeepClone().AsObject();
            forward.Add(original);
        }

        var first = outgoing[0]!.AsObject();
        var fallback = XrayRouteBuilder.Property(first, "tag");
        if (fallback.Length == 0)
        {
            fallback = Default;
            first["tag"] = Default;
        }

        var last = new JsonObject { ["type"] = "field" };
        AddLimits(last, "outboundTag", fallback);
        var settings = new JsonObject { ["decryption"] = "none", ["clients"] = accounts };
        var loop = new JsonObject
        {
            ["tag"] = Return,
            ["protocol"] = "vless",
            ["listen"] = Host,
            ["port"] = _port,
            ["settings"] = settings
        };
        incoming.Add(loop);
        foreach (var rule in forward)
        {
            result.Add(rule);
        }
        routing["rules"] = result;
        return document.ToJsonString();

        void AddLimits(JsonObject source, string field, string target)
        {
            foreach (var (name, client) in paths)
            {
                if (!Selects(source["inboundTag"], client.Tag) || !Selects(source["user"], name))
                {
                    continue;
                }

                var path = GetPath(client.Id, field, target);
                if (registered.Add(path.Tag))
                {
                    var route = ReturnRule(path);
                    result.Add(route);
                    var outbound = Outbound(path, _lanes[client.Id].Port);
                    outgoing.Add(outbound);
                    var member = new JsonObject { ["id"] = path.Credential, ["email"] = path.Email, ["level"] = 1 };
                    accounts.Add(member);
                }

                var copy = source.DeepClone().AsObject();
                copy.Remove("ruleTag");
                copy.Remove(field);
                copy["inboundTag"] = new JsonArray(client.Tag);
                copy["user"] = new JsonArray(name);
                copy["outboundTag"] = path.Tag;
                forward.Add(copy);
            }
        }
    }

    private Dictionary<string, (Guid Id, string Tag)> Profiles(
        JsonArray inbounds,
        IReadOnlyList<NativeXrayClient>? clients)
    {
        var result = new Dictionary<string, (Guid Id, string Tag)>(StringComparer.OrdinalIgnoreCase);
        var names = _lanes.Keys.ToDictionary(NativeXrayBinding.EmailFor);
        foreach (var client in clients ?? [])
        {
            if (client.Bindings is not { } bindings)
            {
                continue;
            }

            foreach (var binding in bindings.Values)
            {
                if (binding.OriginalEmail is { } email && _lanes.ContainsKey(binding.Id))
                {
                    names[email] = binding.Id;
                }
            }
        }
        foreach (var inbound in inbounds)
        {
            var tag = XrayRouteBuilder.Property(inbound, "tag");
            if (inbound?["settings"]?["clients"] is not JsonArray members)
            {
                continue;
            }

            foreach (var member in members)
            {
                var name = XrayRouteBuilder.Property(member, "email");
                if (names.TryGetValue(name, out var id))
                {
                    result[name] = (id, tag);
                }
            }
        }
        return result;
    }

    private Path GetPath(Guid id, string field, string target)
    {
        var key = (id, field, target);
        if (!_paths.TryGetValue(key, out var path))
        {
            var unique = Guid.NewGuid().ToString("N");
            var tag = "ag-meter-exit-" + unique;
            var email = "ag-meter-user-" + unique;
            var credential = Guid.NewGuid().ToString("D");
            path = new Path(tag, email, credential, field, target);
            _paths.Add(key, path);
            _lookup.Add(tag, path);
        }
        return path;
    }

    private static JsonObject Outbound(Path path, int port)
    {
        var settings = new JsonObject
        {
            ["address"] = Host,
            ["port"] = port,
            ["id"] = path.Credential,
            ["encryption"] = "none"
        };
        return new JsonObject { ["protocol"] = "vless", ["tag"] = path.Tag, ["settings"] = settings };
    }

    private static JsonObject ReturnRule(Path path) => new()
    {
        ["type"] = "field",
        ["inboundTag"] = new JsonArray(Return),
        ["user"] = new JsonArray(path.Email),
        [path.Field] = path.Exit
    };

    private bool Selects(JsonNode? selector, string value)
    {
        if (selector is null || selector is JsonArray { Count: 0 })
        {
            return true;
        }

        if (selector is not JsonArray values)
        {
            throw new XrayFailure("xray-settings");
        }
        foreach (var entry in values)
        {
            if (entry is not JsonValue literal || !literal.TryGetValue<string>(out var text))
            {
                throw new XrayFailure("xray-settings");
            }
            if (text == value)
            {
                return true;
            }
            const string generated = "regexp:(?i)^ag-profile-";
            if (text.StartsWith(generated, StringComparison.Ordinal) && text.EndsWith('$'))
            {
                var id = text[generated.Length..^1];
                if (Guid.TryParseExact(id, "N", out var binding))
                {
                    var alias = NativeXrayBinding.EmailFor(binding);
                    if (alias.Equals(value, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    continue;
                }
            }
            if (text.StartsWith("regexp:", StringComparison.Ordinal))
            {
                var expression = text[7..];
                var timeout = TimeSpan.FromMilliseconds(100);
                try
                {
                    if (Regex.IsMatch(value, expression, RegexOptions.NonBacktracking, timeout))
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is NotSupportedException or ArgumentException or RegexMatchTimeoutException)
                {
                    _log.LogWarning(ex, "Could not match an Xray traffic selector");
                    throw new XrayFailure("xray-settings");
                }
            }
        }
        return false;
    }
}
