namespace AmneziaGeo.Server.Core.PersonalSubscriptions;

public enum AccessProtocol
{
    Awg,
    Xray,
}

public enum AssignmentAction
{
    Keep,
    Create,
    Update,
    Revoke,
}

public sealed record AccessInterface(
    Guid ServerId,
    AccessProtocol Protocol,
    string InterfaceId);

public sealed record InterfaceSelection(AccessInterface Target, int? Priority = null);

public sealed record AccessDevice(Guid DeviceId, bool Allowed)
{
    public bool Prepared { get; init; }
}

public sealed record CurrentAssignment(
    Guid DeviceId,
    AccessInterface Target,
    int? Priority = null,
    bool Active = false,
    bool Provisioned = true,
    bool Allowed = true,
    AssignmentAction PendingAction = AssignmentAction.Keep)
{
    public bool Adopted { get; init; }
}

public sealed record CompositionRequest(
    Guid OwnerId,
    bool Enabled,
    IReadOnlyList<AccessDevice> Devices,
    IReadOnlyList<InterfaceSelection> Template,
    IReadOnlyList<InterfaceSelection> Included,
    IReadOnlyList<AccessInterface> Excluded,
    IReadOnlyList<CurrentAssignment> Current,
    IReadOnlySet<Guid> OfflineServers)
{
    public bool TemplateChanged { get; init; }
    public IReadOnlyList<InterfaceSelection>? AdoptedPriorities { get; init; }
}

public sealed record AssignmentPlan(
    Guid OwnerId,
    Guid DeviceId,
    AccessInterface Target,
    int? Priority,
    AssignmentAction Action,
    bool Queued,
    bool Allowed,
    bool Active);

public interface IPersonalComposition
{
    void ValidateTemplate(IReadOnlyList<InterfaceSelection> selection);

    IReadOnlyList<InterfaceSelection> Resolve(
        IReadOnlyList<InterfaceSelection> template,
        IReadOnlyList<InterfaceSelection> included,
        IReadOnlyList<AccessInterface> excluded);

    /// <summary>
    /// Рассчитывает назначения для предпросмотра и применения.
    /// </summary>
    IReadOnlyList<AssignmentPlan> Plan(CompositionRequest request);
}
