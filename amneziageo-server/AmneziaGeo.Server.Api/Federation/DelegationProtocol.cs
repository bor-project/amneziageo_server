using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Services;

namespace AmneziaGeo.Server.Api.Federation;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DelegationRequest(
    string Action,
    Guid Profile = default,
    long Generation = 0,
    string? Protocol = null,
    string? InterfaceId = null,
    Guid? Grant = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrafficPull? Traffic { get; init; }
}

internal sealed record DelegatedInterface(
    Guid Grant,
    string Protocol,
    string InterfaceId,
    string Name,
    string Transport,
    bool Available);

internal sealed record DelegationReply(
    string Status,
    DelegatedInterface[]? Interfaces = null,
    string? Name = null,
    string? Body = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TrafficReport? Traffic { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouteSet? Network { get; init; }

    public override string ToString() => Status;
}

internal interface IPersonalReceiver
{
    Task<DelegationReply?> ReceiveAsync(
        Guid peerId,
        string linkId,
        DelegationRequest request,
        CancellationToken ct);
}
