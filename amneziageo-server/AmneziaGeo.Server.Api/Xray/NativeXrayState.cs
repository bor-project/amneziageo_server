using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record NativeXrayInbound(int Id, string Tag, XrayInterfaceFields Fields, bool Enabled);

internal sealed record NativeXrayClient(
    string Email,
    Guid Credential,
    XrayClientPolicy Policy,
    List<int> InboundIds,
    long Upload = 0,
    long Download = 0,
    long BlockedUntil = 0,
    string[]? DeviceHashes = null,
    Dictionary<string, int>? HostInbounds = null)
{
    public Dictionary<int, NativeXrayBinding>? Bindings { get; init; }

    internal string RuntimeEmail(int inboundId) =>
        Bindings is null ? Email : Bindings[inboundId].RuntimeEmail;
}

internal sealed class NativeXrayState
{
    public string PanelId { get; init; } = Guid.NewGuid().ToString("N");
    public int NextId { get; set; } = 1;
    public List<NativeXrayInbound> Inbounds { get; init; } = [];
    public List<NativeXrayClient> Clients { get; init; } = [];
    public bool RoutingEnabled { get; set; } = true;
    public JsonObject Template { get; set; } = new()
    {
        ["routing"] = new JsonObject { ["domainStrategy"] = "IPOnDemand", ["rules"] = new JsonArray() },
        ["outbounds"] = new JsonArray(new JsonObject { ["protocol"] = "freedom", ["tag"] = "direct" })
    };

    internal NativeXrayState Copy()
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(this);
        return JsonSerializer.Deserialize<NativeXrayState>(data)!;
    }

    internal string? Build(
        int apiPort,
        long now,
        bool includeDisabled = false,
        XrayAdmissionMap? admissions = null)
    {
        var inbounds = new JsonArray();
        foreach (var inbound in Inbounds)
        {
            if (!inbound.Enabled && !includeDisabled)
            {
                continue;
            }

            var fields = inbound.Fields;
            var active = Clients.Where(client => client.InboundIds.Contains(inbound.Id) && NativeXrayClients.IsActive(client, now));
            var users = new List<(Guid Credential, string Email)>();
            foreach (var client in active)
            {
                var credential = admissions is null ? client.Credential : admissions.Resolve(client, inbound.Id);
                if (credential.HasValue)
                {
                    var email = client.RuntimeEmail(inbound.Id);
                    var user = (credential.Value, email);
                    users.Add(user);
                }
            }
            var config = XrayInterfaceBuilder.Create(Guid.Empty, fields, users);
            var stream = JsonSerializer.SerializeToNode(config.StreamSettings)!;
            var reality = stream["realitySettings"]!.AsObject();
            reality.Remove("settings");
            var item = new JsonObject
            {
                ["tag"] = inbound.Tag,
                ["protocol"] = config.Protocol,
                ["port"] = fields.Port,
                ["settings"] = JsonSerializer.SerializeToNode(config.Settings),
                ["streamSettings"] = stream,
                ["sniffing"] = JsonSerializer.SerializeToNode(config.Sniffing)
            };
            if (fields.Listen.Length > 0)
            {
                item["listen"] = fields.Listen;
            }
            inbounds.Add(item);
        }

        if (inbounds.Count == 0)
        {
            return null;
        }
        var document = Template.DeepClone().AsObject();
        NativeXrayBinding.ExpandRoutes(document, Clients);
        document["inbounds"] = inbounds;
        document["log"] = new JsonObject { ["loglevel"] = "warning" };
        document["api"] = new JsonObject
        {
            ["tag"] = "api",
            ["listen"] = $"127.0.0.1:{apiPort}",
            ["services"] = new JsonArray("StatsService", "RoutingService", "HandlerService")
        };
        document["stats"] = new JsonObject();
        var level = new JsonObject
        {
            ["statsUserUplink"] = true,
            ["statsUserDownlink"] = true,
            ["statsUserOnline"] = true
        };
        var levels = new JsonObject { ["0"] = level };
        document["policy"] = new JsonObject { ["levels"] = levels };
        return document.ToJsonString();
    }
}
