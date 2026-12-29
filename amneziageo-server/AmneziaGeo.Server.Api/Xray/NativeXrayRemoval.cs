using System.Text.Json.Nodes;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayUserRemover
{
    Task RemoveUserAsync(string inboundTag, string email, CancellationToken ct);
}

/// <summary>
/// Определяет отзыв одного пользователя VLESS.
/// </summary>
internal sealed record NativeXrayRemoval(string Tag, string Email)
{
    internal static NativeXrayRemoval? Prepare(string before, string after)
    {
        var current = JsonNode.Parse(before);
        var candidate = JsonNode.Parse(after);
        if (current?["inbounds"] is not JsonArray previous || candidate?["inbounds"] is not JsonArray next
            || previous.Count != next.Count)
        {
            return null;
        }

        for (var index = 0; index < previous.Count; index++)
        {
            var inbound = previous[index];
            if (inbound?["protocol"]?.GetValue<string>() != "vless"
                || inbound["tag"]?.GetValue<string>() is not { Length: > 0 } tag
                || inbound["settings"]?["clients"] is not JsonArray users
                || next[index]?["settings"]?["clients"] is not JsonArray remaining
                || users.Count != remaining.Count + 1)
            {
                continue;
            }

            var position = 0;
            while (position < remaining.Count && JsonNode.DeepEquals(users[position], remaining[position]))
            {
                position++;
            }
            if (users[position]?["email"]?.GetValue<string>() is not { Length: > 0 } email)
            {
                return null;
            }

            users.RemoveAt(position);
            if (users.Any(user => string.Equals(user?["email"]?.GetValue<string>(), email, StringComparison.OrdinalIgnoreCase))
                || !JsonNode.DeepEquals(current, candidate))
            {
                return null;
            }
            return new NativeXrayRemoval(tag, email);
        }

        return null;
    }
}
