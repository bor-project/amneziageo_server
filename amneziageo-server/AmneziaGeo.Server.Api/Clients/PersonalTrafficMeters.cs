using System.Globalization;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Traffic;

namespace AmneziaGeo.Server.Api.Clients;

internal readonly record struct AwgCounter(
    long ConfigId,
    TrafficReading Reading,
    string Generation,
    DateTimeOffset SampledAt);

internal sealed record PersonalMeterReading(
    Guid ProfileId,
    Guid DeviceId,
    Guid? PeerId,
    Guid? OriginId,
    long Generation,
    string BindingId,
    long Upload,
    long Download,
    DateTimeOffset SampledAt)
{
    public string CounterGeneration { get; init; } = BindingId;
}

internal sealed class PersonalTrafficMeters
{
    private readonly AppDbContext _db;
    private readonly ClientMeter _awg;
    private readonly NativeXrayRuntime _xray;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalTrafficMeters(
        AppDbContext db,
        ClientMeter awg,
        NativeXrayRuntime xray)
    {
        _db = db;
        _awg = awg;
        _xray = xray;
    }

    internal async Task<IReadOnlyList<PersonalMeterReading>> ReadAsync(CancellationToken ct)
    {
        var bindings = await MeterBindings.ListAsync(_db, ct).ConfigureAwait(false);
        var peers = _awg.Counters;
        var users = _xray.Counters;
        return Match(bindings, peers, users);
    }

    internal static IReadOnlyList<PersonalMeterReading> Match(
        IReadOnlyList<MeterBinding> bindings,
        IReadOnlyDictionary<long, AwgCounter> peers,
        IReadOnlyDictionary<Guid, XrayCounter> users)
    {
        var readings = new List<PersonalMeterReading>(bindings.Count);
        foreach (var link in bindings)
        {
            if (link.Protocol == AccessProtocol.Awg
                && long.TryParse(link.BindingId, NumberStyles.None, CultureInfo.InvariantCulture, out var peer)
                && long.TryParse(link.InterfaceId, NumberStyles.None, CultureInfo.InvariantCulture, out var config)
                && peers.TryGetValue(peer, out var awg) && awg.ConfigId == config)
            {
                var upload = long.CreateSaturating(awg.Reading.Rx);
                var download = long.CreateSaturating(awg.Reading.Tx);
                var reading = new PersonalMeterReading(link.ProfileId, link.DeviceId, link.PeerId, link.OriginId,
                    link.Generation, link.BindingId, upload, download, awg.SampledAt)
                {
                    CounterGeneration = awg.Generation
                };
                readings.Add(reading);
            }
            else if (link.Protocol == AccessProtocol.Xray
                && Guid.TryParseExact(link.BindingId, "D", out var id)
                && users.TryGetValue(id, out var xray))
            {
                var reading = new PersonalMeterReading(link.ProfileId, link.DeviceId, link.PeerId, link.OriginId,
                    link.Generation, link.BindingId, xray.Binding.Upload, xray.Binding.Download, xray.SampledAt);
                readings.Add(reading);
            }
        }
        return readings;
    }
}
