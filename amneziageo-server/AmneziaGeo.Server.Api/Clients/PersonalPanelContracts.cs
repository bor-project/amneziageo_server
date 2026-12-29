using System.Text.Json;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PanelCatalog(
    Guid LocalId,
    IReadOnlyList<PanelInterface> Interfaces,
    AssignmentSignals Signals);

internal record PanelTarget(Guid ServerId, string Protocol, string InterfaceId)
{
    internal AccessInterface Target()
    {
        var protocol = Protocol switch
        {
            "awg" => AccessProtocol.Awg,
            "xray" => AccessProtocol.Xray,
            _ => throw new ArgumentException("Unknown protocol."),
        };
        return new AccessInterface(ServerId, protocol, InterfaceId);
    }

    internal static string Code(AccessProtocol protocol) => protocol switch
    {
        AccessProtocol.Awg => "awg",
        AccessProtocol.Xray => "xray",
        _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
    };
}

internal sealed record PanelInterface(
    Guid ServerId,
    string Server,
    string Protocol,
    string InterfaceId,
    string Name,
    string Transport,
    bool Available,
    bool Local) : PanelTarget(ServerId, Protocol, InterfaceId);

internal record PanelSelection(
    Guid ServerId,
    string Protocol,
    string InterfaceId,
    int? Priority) : PanelTarget(ServerId, Protocol, InterfaceId)
{
    internal InterfaceSelection Selection()
    {
        var target = Target();
        return new InterfaceSelection(target, Priority);
    }

    internal static PanelSelection From(InterfaceSelection item)
    {
        var protocol = Code(item.Target.Protocol);
        return new PanelSelection(item.Target.ServerId, protocol, item.Target.InterfaceId, item.Priority);
    }
}

internal sealed record PanelTemplate(
    long? Id,
    string Name,
    string Stamp,
    IReadOnlyList<PanelSelection> Selection);

internal sealed record PanelProfile(
    Guid ServerId,
    string Protocol,
    string InterfaceId,
    int? Priority,
    Guid Id,
    long Generation,
    string Action,
    bool Allowed,
    bool Provisioned,
    bool Retiring,
    bool Available,
    bool Active,
    string? Name,
    bool Adopted) : PanelSelection(ServerId, Protocol, InterfaceId, Priority);

internal sealed record PanelDevice(
    Guid Id,
    string Name,
    bool Allowed,
    bool Revoked,
    DateTime? LastSeenUtc,
    long PublishedRevision,
    long AppliedRevision,
    bool AwaitingPublication,
    IReadOnlyList<PanelProfile> Profiles,
    bool Bound,
    bool Invitable);

internal sealed record PanelOwner(
    Guid Id,
    string Name,
    long? TemplateId,
    string Stamp,
    int DeviceLimit,
    bool Enabled,
    bool Published,
    string Title,
    IReadOnlyList<PanelSelection> Included,
    IReadOnlyList<PanelTarget> Excluded,
    IReadOnlyList<PanelSelection> Effective,
    IReadOnlyList<PanelDevice> Devices,
    bool RoutesOnDemand = false);

internal sealed record PersonalPanelState(
    IReadOnlyList<PanelInterface> Interfaces,
    IReadOnlyList<PanelTemplate> Templates,
    IReadOnlyList<PanelOwner> Owners);

internal sealed record PanelDraft(
    string Kind,
    string Stamp,
    long? TemplateId = null,
    PanelSelection[]? Selection = null,
    Guid? OwnerId = null,
    string? Name = null,
    int? DeviceLimit = null,
    bool? Enabled = null,
    bool? Published = null,
    PanelSelection[]? Included = null,
    PanelTarget[]? Excluded = null,
    Guid? DeviceId = null,
    bool? Allowed = null,
    string? Confirmation = null,
    bool? RoutesOnDemand = null,
    PanelSelection[]? AdoptedPriorities = null);

internal sealed record PanelChange(
    Guid ServerId,
    string Protocol,
    string InterfaceId,
    int? Priority,
    Guid OwnerId,
    Guid DeviceId,
    string Action,
    bool Active,
    bool Queued) : PanelSelection(ServerId, Protocol, InterfaceId, Priority);

internal sealed record PanelReviewDevice(Guid Id, string Name);

internal sealed record PanelReviewOwner(Guid Id, string Name, PanelReviewDevice[] Devices);

internal sealed record PanelPreview(
    string Confirmation,
    int OwnerCount,
    int DeviceCount,
    IReadOnlyList<PanelChange> Changes,
    IReadOnlyList<PanelSelection> Effective,
    IReadOnlyList<PanelInterface> Interfaces,
    IReadOnlyList<PanelReviewOwner> Owners,
    string TemplateName);

internal static class PanelRevision
{
    internal static string Of<T>(T value)
    {
        var json = JsonSerializer.Serialize(value);
        return SubscriptionAnswer.ConfigRevision(json);
    }
}
