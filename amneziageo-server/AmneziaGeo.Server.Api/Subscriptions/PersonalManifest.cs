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

internal sealed record PersonalPublicationState(long Version, string? Hash, string? Signature, long Applied)
{
    internal static PersonalPublicationState Read(PersonalDeviceEntity device, string? protocol)
    {
        if (protocol is null)
        {
            return new PersonalPublicationState(
                device.PublishedRevision, device.PublishedHash, device.PublishedSignature, device.AppliedRevision);
        }

        var json = protocol == "awg" ? device.AwgSnapshot : device.XraySnapshot;
        return json is null ? new PersonalPublicationState(0, null, null, 0)
            : JsonSerializer.Deserialize<PersonalPublicationState>(json, FederationProtocol.Json)
                ?? throw new InvalidDataException("Missing personal publication state.");
    }

    internal void Save(PersonalDeviceEntity device, string? protocol)
    {
        if (protocol is null)
        {
            device.PublishedRevision = Version;
            device.PublishedHash = Hash;
            device.PublishedSignature = Signature;
            device.AppliedRevision = Applied;
            return;
        }

        var json = JsonSerializer.Serialize(this, FederationProtocol.Json);
        if (protocol == "awg")
        {
            device.AwgSnapshot = json;
        }
        else
        {
            device.XraySnapshot = json;
        }
    }
}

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

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Protocol { get; init; }

    /// <summary>
    /// Закрепляет подпись и номер за содержимым снимка устройства.
    /// </summary>
    internal (string Body, PersonalPublicationState State) Publish(
        FederationSigningIdentity identity,
        PersonalPublicationState previous)
    {
        var content = JsonSerializer.Serialize(this, FederationProtocol.Json);
        var digest = SubscriptionAnswer.ConfigRevision(content);
        var changed = previous.Hash != digest || previous.Signature is null;
        var version = changed ? checked(previous.Version + 1) : previous.Version;
        var current = this with { Version = version };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(current, FederationProtocol.Json);
        var state = previous;
        if (changed)
        {
            var signed = FederationSignatures.SignBytes(identity, bytes);
            state = previous with { Hash = digest, Version = version, Signature = signed.Signature };
        }

        var payload = Base64Url.EncodeToString(bytes);
        var envelope = new FederationSignedMessage(identity.ServerId, payload, state.Signature!);
        var body = JsonSerializer.Serialize(envelope, FederationProtocol.Json);
        return (body, state);
    }
}
