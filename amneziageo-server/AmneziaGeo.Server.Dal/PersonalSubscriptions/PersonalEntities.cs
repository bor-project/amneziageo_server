using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Dal;

public sealed class PersonalOwnerEntity
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public long? TemplateId { get; set; }
    public bool Enabled { get; set; } = true;
    public bool RoutesOnDemand { get; set; }
    public int DeviceLimit { get; set; }
    public long Revision { get; set; }
}

public sealed class PersonalSubscriptionEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public required string TokenHash { get; set; }
    public required string ProtectedToken { get; set; }
    public bool Published { get; set; }
}

public sealed class PersonalDeviceEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public required string HardwareHash { get; set; }
    public string? TokenHash { get; set; }
    public string? ProtectedToken { get; set; }
    public string? InstallationHash { get; set; }
    public bool Revoked { get; set; }
    public DateTime? LastSeenUtc { get; set; }
    public required string Name { get; set; }
    public bool Allowed { get; set; }
    public long PublishedRevision { get; set; }
    public string? PublishedHash { get; set; }
    public string? PublishedSignature { get; set; }
    public long AppliedRevision { get; set; }
    public string? AwgSnapshot { get; set; }
    public string? XraySnapshot { get; set; }
}

public sealed class PersonalTemplateTargetEntity
{
    public Guid Id { get; set; }
    public long? TemplateId { get; set; }
    public Guid ServerId { get; set; }
    public AccessProtocol Protocol { get; set; }
    public required string InterfaceId { get; set; }
    public int? Priority { get; set; }
}

public sealed class PersonalOverrideEntity
{
    public Guid OwnerId { get; set; }
    public Guid ServerId { get; set; }
    public AccessProtocol Protocol { get; set; }
    public required string InterfaceId { get; set; }
    public bool Excluded { get; set; }
    public int? Priority { get; set; }
}

public sealed class PersonalProfileEntity : IProfileBinding, IClientSettingsRow
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ClientSettingsJson { get; set; }

    public Guid Id { get; set; }
    public Guid DeviceId { get; set; }
    public Guid ServerId { get; set; }
    public AccessProtocol Protocol { get; set; }
    public required string InterfaceId { get; set; }
    public int? Priority { get; set; }
    public string? Name { get; set; }
    public bool Adopted { get; set; }
    public string? LegacyMember { get; set; }
    public long Generation { get; set; }
    public AssignmentAction PendingAction { get; set; }
    public bool Allowed { get; set; }
    public bool Provisioned { get; set; }
    public bool Retiring { get; set; }
    public string? BindingId { get; set; }
    public Guid? RemoteGrantId { get; set; }
    public long? WithdrawnThrough { get; set; }
}
