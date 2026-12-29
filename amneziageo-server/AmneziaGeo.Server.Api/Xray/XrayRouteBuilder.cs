using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Routing.Balance;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Route;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayRouteInbound(Guid Id, string Name, string Tag);
internal sealed record XrayRouteUser(Guid Id, string Name, string Email, Guid[] Inbounds);
internal sealed record XrayRouteIssue(long? Rule, string Code, string Detail, bool Blocking = true);
internal sealed record XrayRouteChange(
    JsonObject Template,
    string Revision,
    string Probe,
    IReadOnlyList<XrayRouteIssue> Issues,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    IReadOnlyList<string> Changed);

internal static class XrayRouteBuilder
{
    internal const string Prefix = "amneziageo-routing-";
    internal const string Direct = Prefix + "direct";
    internal const string Block = Prefix + "block";
    internal const string Probe = Prefix + "probe";
    internal const string Revision = Prefix + "revision";
    internal const string Held = Prefix + "held";
    internal const string Dns = Prefix + "dns";
    private const string ObserverTag = Prefix + "observer";

    internal static string Selector(Guid id) => "xray:" + id.ToString("D");

    internal static string MarkTag(uint mark) => Prefix + "mark-" + mark.ToString("x", CultureInfo.InvariantCulture);

    internal static string LinkedTag(long id) => "amneziageo-path-" + id.ToString(CultureInfo.InvariantCulture) + "-out";

    internal static XrayRouteChange Build(
        JsonObject before,
        RoutePlan plan,
        IReadOnlyList<XrayRouteInbound> inbounds,
        IReadOnlyList<XrayRouteUser> clients,
        bool sharedNetwork,
        string? resolver,
        bool enabled,
        IReadOnlyList<XrayStandInProfile>? profiles = null)
    {
        var after = (JsonObject)before.DeepClone();
        var routing = Object(after, "routing");
        var rules = Array(routing, "rules");
        var outbounds = Array(after, "outbounds");
        var balancers = Array(routing, "balancers");
        var old = Owned(after, rules, outbounds, balancers);
        var issues = new List<XrayRouteIssue>();
        XrayRouteDns.Remove(after, outbounds);
        Strip(rules, "ruleTag");
        Strip(outbounds, "tag");
        Strip(balancers, "tag");
        var observer = Observer();
        if (JsonNode.DeepEquals(after["observatory"], observer)
            && !balancers.Any(item => Property(item, "fallbackTag").Length > 0))
        {
            after.Remove("observatory");
        }
        if (!enabled)
        {
            var retained = Owned(after, rules, outbounds, balancers);
            return Change(after, before, string.Empty, issues, old, retained);
        }

        if (inbounds.Count == 0)
        {
            issues.Add(new XrayRouteIssue(null, "no-inbounds", string.Empty));
        }
        if (Property(routing, "script").Length > 0)
        {
            issues.Add(new XrayRouteIssue(null, "routing-script", string.Empty));
        }
        if (outbounds.Count == 0)
        {
            issues.Add(new XrayRouteIssue(null, "outbounds-empty", string.Empty));
        }
        var available = outbounds.Select(item => Property(item, "tag")).ToArray();
        var generated = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var groups = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var list = new List<JsonObject>();
        var managedTags = inbounds.Select(inbound => inbound.Tag).Distinct(StringComparer.Ordinal).ToArray();
        var selectors = clients.ToDictionary(client => Selector(client.Id), StringComparer.OrdinalIgnoreCase);
        var needsIpResolution = false;
        var hasBalancer = false;
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        var slots = new XrayBalanceSlots(plan.Ways.Outbounds);
        if (resolver is not null && IPEndPoint.TryParse(resolver, out var endpoint) && managedTags.Length > 0)
        {
            if (after["dns"] is not null)
            {
                var issue = new XrayRouteIssue(null, "resolver-conflict", string.Empty);
                issues.Add(issue);
            }
            else
            {
                XrayRouteDns.Bind(after, resolver);
            }
            if (profiles is { Count: > 0 })
            {
                EnsureBlock();
                foreach (var profile in profiles)
                {
                    var alias = Pattern(profile.Email);
                    var name = XrayStandIns.Marker + profile.Id.ToString("N");
                    var intercept = Rule(name, [profile.Tag], [alias], null);
                    intercept["ip"] = XrayStandIns.Destinations();
                    intercept["outboundTag"] = Block;
                    list.Add(intercept);
                }
            }
            var settings = XrayRouteDns.Redirect(endpoint);
            var outbound = Freedom(Dns, settings);
            generated.Add(Dns, outbound);
            var dns = Rule(Prefix + "dns-rule", managedTags, [], null);
            dns["network"] = "tcp,udp";
            dns["port"] = "53";
            dns["outboundTag"] = Dns;
            list.Add(dns);
        }
        else if (plan.Dns.IsEnabled && managedTags.Length > 0)
        {
            issues.Add(new XrayRouteIssue(null, "resolver-unavailable", string.Empty, Blocking: false));
        }

        foreach (var leg in plan.Legs.Where(leg => leg.Rule.IsEnabled))
        {
            var entry = leg.Rule;
            var targets = inbounds.Where(inbound => Selects(entry.Inbounds, inbound.Id)).ToArray();
            if (targets.Length == 0)
            {
                if (entry.Inbounds.Any(RouteRules.IsXraySelector))
                {
                    issues.Add(new XrayRouteIssue(entry.Id, "inbound-unavailable", entry.Name, Blocking: false));
                }
                continue;
            }
            if (entry.Clients.Count > 0 && !entry.Clients.Any(selectors.ContainsKey))
            {
                if (entry.Clients.Any(RouteRules.IsXraySelector))
                {
                    issues.Add(new XrayRouteIssue(entry.Id, "client-unavailable", entry.Name, Blocking: false));
                }
                continue;
            }
            if (!leg.IsOnHost)
            {
                var code = leg.Fault?.Code ?? "rule-unavailable";
                issues.Add(new XrayRouteIssue(entry.Id, code, entry.Name));
                continue;
            }
            if (entry.ProxyChoice is { Length: > 0 })
            {
                issues.Add(new XrayRouteIssue(entry.Id, "proxy-choice", entry.Name));
                continue;
            }

            var address = leg.Cidrs4.Concat(leg.Cidrs6).ToArray();
            var names = leg.Domains.Select(Domain).Distinct(StringComparer.Ordinal).ToArray();
            needsIpResolution |= address.Length > 0 && entry.HasTargets;
            var exit = Exit(leg);
            if (exit is null)
            {
                continue;
            }
            foreach (var target in targets)
            {
                var users = Users(entry, target, selectors);
                if (entry.Clients.Count > 0 && users.Length == 0)
                {
                    continue;
                }
                var id = entry.Id.ToString(CultureInfo.InvariantCulture);
                var key = Prefix + "rule-" + id + "-" + target.Id.ToString("N");
                if (leg.Exit is { Strategy: BalanceStrategy.ClientAffinity, IsSpread: true })
                {
                    var selected = clients.Where(client => client.Inbounds.Contains(target.Id)
                        && (entry.Clients.Count == 0 || entry.Clients.Contains(Selector(client.Id), StringComparer.OrdinalIgnoreCase)));
                    foreach (var group in selected.GroupBy(client => Affinity(leg.Exit, client.Id)))
                    {
                        var patterns = group.Select(client => Pattern(client.Email)).Distinct(StringComparer.Ordinal).ToArray();
                        var routeKey = key + "-" + group.Key.ToString("x", CultureInfo.InvariantCulture);
                        var tag = Register(group.Key);
                        Add(routeKey, patterns, "outboundTag", tag);
                    }

                    if (entry.Clients.Count == 0)
                    {
                        var mark = Affinity(leg.Exit, target.Id);
                        var tag = Register(mark);
                        Add(key, [], "outboundTag", tag);
                    }
                }
                else
                {
                    Add(key, users, exit.Value.Key, exit.Value.Tag);
                }

                void Add(string ruleKey, string[] patterns, string field, string destination)
                {
                    if (!entry.HasTargets || names.Length > 0)
                    {
                        var fields = Rule(ruleKey + "-domain", [target.Tag], patterns, entry);
                        fields[field] = destination;
                        if (entry.HasTargets)
                        {
                            fields["domain"] = Values(names);
                        }
                        if (profiles is { Count: > 0 } && entry.Protocol == RouteProtocol.BitTorrent
                            && entry.Action == RouteAction.Block && !entry.HasTargets)
                        {
                            var guard = fields.DeepClone().AsObject();
                            guard["ruleTag"] = ruleKey + "-standguard";
                            guard["ip"] = XrayStandIns.Destinations();
                            list.Insert(0, guard);
                        }
                        list.Add(fields);
                    }
                    if (entry.HasTargets && address.Length > 0)
                    {
                        var fields = Rule(ruleKey + "-ip", [target.Tag], patterns, entry);
                        fields[field] = destination;
                        fields["ip"] = Values(address);
                        list.Add(fields);
                    }
                }
            }
        }

        if (needsIpResolution && !string.Equals(Property(routing, "domainStrategy"), "IPOnDemand", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new XrayRouteIssue(null, "domain-strategy", string.Empty, Blocking: false));
        }
        if (list.Count == 0)
        {
            var retained = Owned(after, rules, outbounds, balancers);
            return Change(after, before, string.Empty, issues, old, retained);
        }

        if (hasBalancer)
        {
            foreach (var (mark, count) in slots.Reserve(old.Keys))
            {
                Register(mark);
                for (var index = 0; index < count; index++)
                {
                    Register(mark, index);
                }
            }
        }

        var payload = JsonSerializer.Serialize(new { list, generated, groups });
        var fingerprint = Hash(payload);
        var probe = "amneziageo-" + fingerprint[..20].ToLowerInvariant() + ".invalid";
        EnsureBlock(Probe);
        var check = Rule(Revision, managedTags, [], null);
        var domains = new[] { "full:" + probe };
        check["domain"] = Values(domains);
        check["outboundTag"] = Probe;
        list.Insert(0, check);

        var start = rules.TakeWhile(item => Property(item, "outboundTag") == "api").Count();
        foreach (var item in list.AsEnumerable().Reverse())
        {
            rules.Insert(start, item);
        }
        foreach (var item in generated.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            outbounds.Add(item.Value);
        }
        foreach (var item in groups.Values)
        {
            balancers.Add(item);
        }
        if ((hasBalancer || groups.Count > 0) && after["observatory"] is null && after["burstObservatory"] is null)
        {
            after["observatory"] = observer;
        }
        var next = Owned(after, rules, outbounds, balancers);
        return Change(after, before, probe, issues, old, next);

        (string Key, string Tag)? Exit(RouteLeg leg)
        {
            if (leg.Rule.Action == RouteAction.Out)
            {
                var name = leg.Rule.Outbound.Trim();
                if (sharedNetwork)
                {
                    Reserve(name);
                }
                else if (plan.Ways.Balancer(name)?.Strategy is BalanceStrategy.RoundRobin or BalanceStrategy.Weighted
                    or BalanceStrategy.ClientAffinity or BalanceStrategy.LeastLoad)
                {
                    issues.Add(new XrayRouteIssue(leg.Rule.Id, "balance-strategy", leg.Rule.Name));
                    return null;
                }
            }
            if (leg.IsHeld)
            {
                EnsureBlock(Held);
                return ("outboundTag", Held);
            }
            if (leg.IsBlock)
            {
                EnsureBlock();
                return ("outboundTag", Block);
            }
            if (leg.IsDirect)
            {
                var direct = Register(0);
                return ("outboundTag", direct);
            }

            var members = new List<string>();
            foreach (var mark in leg.Exit.Marks)
            {
                if (sharedNetwork || mark == 0)
                {
                    var local = Register(mark);
                    members.Add(local);
                    continue;
                }

                var outbound = plan.Ways.Outbounds.SingleOrDefault(one => one.Mark == mark);
                var tag = outbound is null ? string.Empty : LinkedTag(outbound.Id);
                if (tag.Length == 0 || !available.Contains(tag, StringComparer.Ordinal)
                    || available.Count(item => item.StartsWith(tag, StringComparison.Ordinal)) != 1)
                {
                    var detail = outbound is null ? leg.Rule.Name : outbound.Name + " → " + tag;
                    issues.Add(new XrayRouteIssue(leg.Rule.Id, "remote-outbound", detail));
                    return null;
                }
                members.Add(tag);
            }
            if (members.Count == 1)
            {
                return ("outboundTag", members[0]);
            }
            if (leg.Exit.Strategy == BalanceStrategy.ClientAffinity)
            {
                return ("outboundTag", members[0]);
            }

            var strategy = "random";
            if (leg.Exit.Strategy == BalanceStrategy.RoundRobin)
            {
                strategy = "roundRobin";
                members = leg.Exit.Marks.Select((mark, index) => XrayBalanceSlots.SlotTag(mark, index)).ToList();
            }
            else if (leg.Exit.Strategy == BalanceStrategy.Weighted)
            {
                members.Clear();
                foreach (var bucket in leg.Exit.Distribution.GroupBy(mark => mark))
                {
                    var count = bucket.Count();
                    for (var index = 0; index < count; index++)
                    {
                        members.Add(XrayBalanceSlots.SlotTag(bucket.Key, index));
                    }
                }
            }
            else if (leg.Exit.Strategy != BalanceStrategy.Random || members.Count == 0)
            {
                issues.Add(new XrayRouteIssue(leg.Rule.Id, "balance-strategy", leg.Rule.Name));
                return null;
            }

            EnsureBlock(Held);
            var group = Prefix + "balancer-" + leg.Rule.Id.ToString(CultureInfo.InvariantCulture);
            groups[group] = new JsonObject
            {
                ["tag"] = group,
                ["selector"] = Values(members),
                ["strategy"] = new JsonObject { ["type"] = strategy },
                ["fallbackTag"] = Held
            };
            return ("balancerTag", group);
        }

        void Reserve(string name)
        {
            if (!reserved.Add(name))
            {
                return;
            }

            EnsureBlock(Held);
            if (plan.Ways.Balancer(name) is { } balancer)
            {
                hasBalancer = true;
                slots.Include(balancer);
                foreach (var member in balancer.Members)
                {
                    if (plan.Ways.Outbound(member) is { } candidate)
                    {
                        Register(candidate.Mark);
                    }
                }
            }
            else if (plan.Ways.Outbound(name) is { } outbound)
            {
                Register(outbound.Mark);
            }
        }

        string Register(uint mark, int? slot = null)
        {
            var tag = slot is { } index ? XrayBalanceSlots.SlotTag(mark, index) : mark == 0 ? Direct : MarkTag(mark);
            if (!generated.ContainsKey(tag))
            {
                var outbound = mark == 0 ? Freedom(tag) : Marked(tag, mark);
                if (resolver is not null && outbound["settings"] is JsonObject options)
                {
                    options["targetStrategy"] = "ForceIP";
                }
                generated.Add(tag, outbound);
            }
            return tag;
        }

        void EnsureBlock(string tag = Block)
        {
            if (generated.ContainsKey(tag))
            {
                return;
            }
            var rule = new JsonObject { ["action"] = "block", ["delay"] = "0" };
            var settings = new JsonObject { ["firewall"] = new JsonArray(rule) };
            var outbound = Freedom(tag, settings);
            generated.TryAdd(tag, outbound);
        }
    }

    private static uint Affinity(RouteExit exit, Guid identity)
    {
        var key = identity.ToByteArray();
        return exit.ForClient(key);
    }

    internal static string Pattern(string email) => "regexp:(?i)^" + System.Text.RegularExpressions.Regex.Escape(email) + "$";

    private static bool Selects(IReadOnlyList<string> selectors, Guid id) =>
        selectors.Count == 0 || selectors.Contains(Selector(id), StringComparer.OrdinalIgnoreCase);

    private static string[] Users(RouteRule entry, XrayRouteInbound inbound, IReadOnlyDictionary<string, XrayRouteUser> clients) =>
        [.. entry.Clients.Where(clients.ContainsKey).Select(selector => clients[selector])
            .Where(client => client.Inbounds.Contains(inbound.Id))
            .Select(client => Pattern(client.Email))
            .Distinct(StringComparer.Ordinal)];

    private static JsonObject Rule(string tag, IReadOnlyList<string> inbounds, IReadOnlyList<string> users, RouteRule? entry)
    {
        var rule = new JsonObject { ["type"] = "field", ["ruleTag"] = tag, ["inboundTag"] = Values(inbounds) };
        if (users.Count > 0)
        {
            rule["user"] = Values(users);
        }
        if (entry is null)
        {
            return rule;
        }
        if (entry.Ports.Count > 0)
        {
            rule["port"] = string.Join(',', entry.Ports);
        }
        if (entry.SourcePorts.Count > 0)
        {
            rule["sourcePort"] = string.Join(',', entry.SourcePorts);
        }
        if (entry.Protocol is RouteProtocol.Tcp or RouteProtocol.Udp)
        {
            rule["network"] = entry.Protocol;
        }
        if (entry.Protocol == RouteProtocol.BitTorrent)
        {
            rule["protocol"] = Values(["bittorrent"]);
        }
        return rule;
    }

    private static JsonObject Freedom(string tag, JsonObject? settings = null) =>
        new() { ["tag"] = tag, ["protocol"] = "freedom", ["settings"] = settings ?? new JsonObject() };

    private static JsonObject Marked(string tag, uint mark)
    {
        var outbound = Freedom(tag);
        outbound["streamSettings"] = new JsonObject
        {
            ["sockopt"] = new JsonObject { ["mark"] = mark }
        };
        return outbound;
    }

    private static string Domain(GeoDomain domain) => domain.Kind switch
    {
        GeoDomainKind.Domain => "domain:" + domain.Value,
        GeoDomainKind.Full => "full:" + domain.Value,
        GeoDomainKind.Regex => "regexp:" + domain.Value,
        _ => "keyword:" + domain.Value
    };

    private static JsonArray Values(IEnumerable<string> strings) =>
        new(strings.Select(text => (JsonNode?)JsonValue.Create(text)).ToArray());

    internal static string Property(JsonNode? item, string name) =>
        item is JsonObject entry && entry[name] is JsonValue field && field.TryGetValue<string>(out var value)
            ? value
            : string.Empty;

    private static JsonObject Object(JsonObject parent, string name)
    {
        if (parent[name] is null)
        {
            parent[name] = new JsonObject();
        }
        return parent[name] as JsonObject ?? throw new XrayFailure("xray-response");
    }

    private static JsonArray Array(JsonObject parent, string name)
    {
        if (parent[name] is null)
        {
            parent[name] = new JsonArray();
        }
        return parent[name] as JsonArray ?? throw new XrayFailure("xray-response");
    }

    private static void Strip(JsonArray items, string key)
    {
        foreach (var item in items.Where(item => Property(item, key).StartsWith(Prefix, StringComparison.Ordinal)).ToArray())
        {
            items.Remove(item);
        }
    }

    private static JsonObject Observer() => new()
    {
        ["subjectSelector"] = new JsonArray(ObserverTag),
        ["probeURL"] = "http://127.0.0.1:0/",
    };

    private static Dictionary<string, string> Owned(JsonObject template, JsonArray rules, JsonArray outbounds, JsonArray balancers)
    {
        var items = rules.Select(item => (Tag: Property(item, "ruleTag"), Item: item))
            .Concat(outbounds.Concat(balancers).Select(item => (Tag: Property(item, "tag"), Item: item)))
            .Where(item => item.Tag.StartsWith(Prefix, StringComparison.Ordinal))
            .ToDictionary(item => item.Tag, item => item.Item!.ToJsonString(), StringComparer.Ordinal);
        if (XrayRouteDns.Owned(template))
        {
            var document = template["dns"]!.ToJsonString();
            items.Add(XrayRouteDns.Tag, document);
        }
        var observer = Observer();
        if (JsonNode.DeepEquals(template["observatory"], observer))
        {
            items.Add(ObserverTag, observer.ToJsonString());
        }
        return items;
    }

    private static XrayRouteChange Change(
        JsonObject after,
        JsonObject before,
        string probe,
        IReadOnlyList<XrayRouteIssue> issues,
        Dictionary<string, string> old,
        Dictionary<string, string> next)
    {
        var added = next.Keys.Except(old.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var removed = old.Keys.Except(next.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var changed = next.Keys.Where(tag => old.TryGetValue(tag, out var saved) && saved != next[tag])
            .Order(StringComparer.Ordinal).ToArray();
        var revision = Hash(before.ToJsonString() + "\n" + after.ToJsonString());
        return new XrayRouteChange(after, revision, probe, issues, added, removed, changed);
    }

    private static string Hash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexString(digest);
    }
}
