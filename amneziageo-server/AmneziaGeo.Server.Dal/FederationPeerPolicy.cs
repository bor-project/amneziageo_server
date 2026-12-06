using System.Text.Json;

namespace AmneziaGeo.Server.Dal;

public sealed record FederationRolePolicy(string Role, bool SendCatalog, bool ReceiveCatalog, bool Trusted,
    bool ReceiveReplicas, bool ServeReplicas, bool AllowRecovery = false);

public sealed record FederationPeerPolicy(long Revision, bool AutomaticRefresh, FederationRolePolicy[] Roles)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    public bool IsValidFor(string rolesJson) => IsValidFor(PairedRoles(rolesJson));

    internal bool IsValidFor(FederationRolePolicy[] paired) =>
        Roles is { } requested && requested.Length == paired.Length
        && requested.All(role => role is not null && paired.Any(limit => Fits(role, limit)))
        && requested.Select(role => role.Role).Distinct(StringComparer.Ordinal).Count() == requested.Length;

    internal static FederationPeerPolicy Read(string rolesJson, string? policyJson, long revision, bool automaticRefresh)
    {
        var paired = PairedRoles(rolesJson);
        if (policyJson is null)
        {
            return new FederationPeerPolicy(revision, automaticRefresh, paired);
        }

        var policy = new FederationPeerPolicy(revision, automaticRefresh,
            JsonSerializer.Deserialize<FederationRolePolicy[]>(policyJson, Json) ?? []);
        return policy.IsValidFor(paired) ? policy : new FederationPeerPolicy(revision, false, []);
    }

    private static bool Fits(FederationRolePolicy role, FederationRolePolicy limit) => role.Role == limit.Role
        && (!role.SendCatalog || limit.SendCatalog)
        && (!role.ReceiveCatalog || limit.ReceiveCatalog)
        && (!role.Trusted || limit.SendCatalog && IsReplicaRole(role.Role))
        && (!role.ReceiveReplicas || limit.ReceiveReplicas)
        && (!role.ServeReplicas || role.ReceiveReplicas)
        && (!role.AllowRecovery || role.ReceiveReplicas && role.ServeReplicas && limit.ReceiveReplicas);

    private static FederationRolePolicy[] PairedRoles(string rolesJson)
    {
        using var document = JsonDocument.Parse(rolesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var roles = new List<FederationRolePolicy>();
        foreach (var role in document.RootElement.EnumerateArray())
        {
            if (role.ValueKind != JsonValueKind.Object
                || !role.TryGetProperty("role", out var name) || name.ValueKind != JsonValueKind.String
                || name.GetString() is not { } kind || kind is not ("amnezia" or "updates" or "subscriptions" or "configs")
                || !role.TryGetProperty("direction", out var direction) || direction.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var send = direction.GetString() is "send" or "both";
            var receive = direction.GetString() is "receive" or "both";
            var replicas = receive && IsReplicaRole(kind);
            roles.Add(new FederationRolePolicy(kind, send, receive, false, replicas, replicas));
        }

        return [.. roles];
    }

    private static bool IsReplicaRole(string role) => role is "subscriptions" or "configs";
}
