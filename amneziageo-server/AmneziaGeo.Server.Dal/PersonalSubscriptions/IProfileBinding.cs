using AmneziaGeo.Server.Core.PersonalSubscriptions;

namespace AmneziaGeo.Server.Dal;

public interface IProfileBinding
{
    Guid Id { get; }
    Guid DeviceId { get; }
    Guid ServerId { get; }
    AccessProtocol Protocol { get; }
    string InterfaceId { get; }
    string? BindingId { get; set; }
    long Generation { get; }
    bool Allowed { get; }
    bool Provisioned { get; }
    bool Retiring { get; }
    AssignmentAction PendingAction { get; }
}
