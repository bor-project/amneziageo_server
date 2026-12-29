using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XrayCounter(NativeXrayBinding Binding, DateTimeOffset SampledAt)
{
    internal static IReadOnlyDictionary<Guid, XrayCounter> Capture(
        NativeXrayState state,
        NativeXrayUsage sample,
        long now)
    {
        var time = DateTimeOffset.FromUnixTimeMilliseconds(now);
        var readings = new Dictionary<Guid, XrayCounter>();
        foreach (var client in state.Clients)
        {
            if (client.Bindings is not { } bindings)
            {
                continue;
            }

            foreach (var binding in bindings.Values)
            {
                var name = binding.RuntimeEmail;
                var up = $"user>>>{name}>>>traffic>>>uplink";
                var down = $"user>>>{name}>>>traffic>>>downlink";
                if (sample.Traffic.ContainsKey(up) || sample.Traffic.ContainsKey(down))
                {
                    var reading = new XrayCounter(binding, time);
                    readings.Add(binding.Id, reading);
                }
            }
        }
        return readings;
    }
}

internal sealed record NativeXrayBinding(Guid Id, long Upload = 0, long Download = 0)
{
    public string? OriginalEmail { get; init; }

    internal string RuntimeEmail => OriginalEmail ?? EmailFor(Id);

    internal static string EmailFor(Guid id) => $"ag-profile-{id:N}";

    internal static XrayRouteQuestion ResolveProbe(NativeXrayState state, XrayRouteQuestion question)
    {
        if (question.Email.Length == 0)
        {
            return question;
        }

        var inbound = state.Inbounds.FirstOrDefault(row => row.Tag == question.Tag);
        var client = state.Clients.FirstOrDefault(row => row.Bindings is not null
            && string.Equals(row.Email, question.Email, StringComparison.OrdinalIgnoreCase));
        if (inbound is null || client?.Bindings?.ContainsKey(inbound.Id) != true)
        {
            return question;
        }

        return question with { Email = client.RuntimeEmail(inbound.Id) };
    }

    internal static void ExpandRoutes(JsonObject document, IReadOnlyList<NativeXrayClient> clients)
    {
        if (document["routing"]?["rules"] is not JsonArray rules)
        {
            return;
        }

        var users = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            if (client.Bindings is not { Count: > 0 } bindings)
            {
                continue;
            }

            var names = bindings.Values.Select(binding => binding.RuntimeEmail).ToArray();
            users[client.Email] = names;
            var pattern = XrayRouteBuilder.Pattern(client.Email);
            users[pattern] = names.Select(XrayRouteBuilder.Pattern).ToArray();
        }

        if (users.Count == 0)
        {
            return;
        }

        foreach (var rule in rules)
        {
            if (rule?["user"] is not JsonArray selected)
            {
                continue;
            }

            for (var index = selected.Count - 1; index >= 0; index--)
            {
                if (selected[index] is JsonValue value && value.TryGetValue<string>(out var name)
                    && users.TryGetValue(name, out var aliases))
                {
                    selected.RemoveAt(index);
                    foreach (var alias in aliases)
                    {
                        selected.Insert(index, alias);
                    }
                }
            }
        }
    }
}
