using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PersonalGrant(
    Guid ProfileId,
    Guid DeviceId,
    Guid ServerId,
    string InterfaceId,
    string? BindingId,
    string OwnerName,
    string DeviceName,
    long? TemplateId)
{
    public bool Delegated { get; init; }
}

internal interface IPersonalProvisioner
{
    AccessProtocol Protocol { get; }

    Task EnsureAsync(PersonalGrant grant, CancellationToken ct);

    Task RevokeAsync(PersonalGrant grant, CancellationToken ct);
}
