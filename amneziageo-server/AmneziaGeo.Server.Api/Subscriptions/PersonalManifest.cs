using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Services;
using System.Buffers.Text;
using System.Text.Json;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Subscriptions;

internal sealed record PersonalItem(
    Guid Id,
    Guid Server,
    string Protocol,
    long Generation,
    int Order,
    int? Priority,
    string State,
    string? Name,
    string? Revision,
    string? Url,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LegacyMember = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProfileRoutes? Routes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ClientSettingsSnapshot? ClientSettings = null);

internal sealed record PersonalRevocation(Guid Id, long Generation);

internal sealed record PersonalManifest(
    string Purpose,
    int Format,
    Guid Issuer,
    string SigningKey,
    Guid Subscription,
    Guid Device,
    long Version,
    string State,
    string Title,
    IReadOnlyList<string> Mirrors,
    IReadOnlyList<PersonalItem> Items,
    IReadOnlyList<PersonalRevocation> Revoked)
{
    internal const string Usage = "personal-subscription-v2";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoutingCatalogStamp? RoutingCatalog { get; init; }

    /// <summary>
    /// Закрепляет подпись и номер за содержимым снимка устройства.
    /// </summary>
    internal string Publish(FederationSigningIdentity identity, PersonalDeviceEntity device)
    {
        var content = JsonSerializer.Serialize(this, FederationProtocol.Json);
        var digest = SubscriptionAnswer.ConfigRevision(content);
        var changed = device.PublishedHash != digest || device.PublishedSignature is null;
        var version = changed ? checked(device.PublishedRevision + 1) : device.PublishedRevision;
        var current = this with { Version = version };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(current, FederationProtocol.Json);
        if (changed)
        {
            var signed = FederationSignatures.SignBytes(identity, bytes);
            device.PublishedHash = digest;
            device.PublishedRevision = version;
            device.PublishedSignature = signed.Signature;
        }

        var payload = Base64Url.EncodeToString(bytes);
        var envelope = new FederationSignedMessage(identity.ServerId, payload, device.PublishedSignature!);
        return JsonSerializer.Serialize(envelope, FederationProtocol.Json);
    }
}
