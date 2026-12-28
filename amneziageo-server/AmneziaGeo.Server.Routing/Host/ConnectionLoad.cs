using AmneziaGeo.Server.Awg.Netlink;
using AmneziaGeo.Server.Routing.Probe;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Routing.Host;

/// <summary>
/// Samples marked connections for active load balancers.
/// </summary>
public sealed class ConnectionLoad
{
    private readonly Lock _sync = new();
    private readonly TimeProvider _clock;
    private readonly ILogger<ConnectionLoad> _logger;
    private readonly Func<IReadOnlyDictionary<uint, int>> _read;
    private long? _sample;
    private IReadOnlyDictionary<uint, int>? _counts;

    /// <summary>
    /// ctor
    /// </summary>
    public ConnectionLoad(
        TimeProvider clock,
        ILogger<ConnectionLoad> logger,
        Func<IReadOnlyDictionary<uint, int>>? read = null)
    {
        _clock = clock;
        _logger = logger;
        _read = read ?? ConntrackLoad.Read;
    }

    public IReadOnlyDictionary<uint, int>? Read()
    {
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (_sample is { } at && _clock.GetElapsedTime(at, now) < ProbeDefaults.Tick)
            {
                return _counts;
            }

            try
            {
                _counts = _read();
            }
            catch (Exception ex) when (ex is NetlinkException or IOException or DllNotFoundException or EntryPointNotFoundException)
            {
                if (_sample is null || _counts is not null)
                {
                    _logger.LogWarning(ex, "Could not measure marked connections");
                }
                _counts = null;
            }

            _sample = now;
            return _counts;
        }
    }
}
