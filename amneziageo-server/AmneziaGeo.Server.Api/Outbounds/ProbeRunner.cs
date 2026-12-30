using System.Collections.Concurrent;
using AmneziaGeo.Server.Routing.Outbound;
using AmneziaGeo.Server.Routing.Probe;

namespace AmneziaGeo.Server.Api.Outbounds;

/// <summary>
/// Sends the probe of one outbound and keeps what it came to.
/// </summary>
public sealed class ProbeRunner
{
    private readonly IProbeLink _link;

    private readonly ProbeLive _live;

    private readonly TimeProvider _time;

    private readonly ILogger<ProbeRunner> _logger;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pending = new(StringComparer.Ordinal);

    /// <summary>
    /// ctor
    /// </summary>
    public ProbeRunner(IProbeLink link, ProbeLive live, TimeProvider time, ILogger<ProbeRunner> logger)
    {
        _link = link;
        _live = live;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Sends the probe of an outbound and tells whether it changed sides.
    /// </summary>
    public async Task<bool> RunAsync(OutboundConfig outbound, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outbound);

        if (_live.Begin(outbound) is not { } attempt || ProbeTarget.ForOutbound(outbound) is not { } target)
        {
            return false;
        }

        var gate = _pending.GetOrAdd(outbound.Name, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_live.IsCurrent(attempt))
            {
                return false;
            }

            var started = _time.GetTimestamp();
            var outcome = await _link
                .ReachAsync(target, outbound.Mark, ProbeDefaults.Wait, ct)
                .ConfigureAwait(false);
            var at = _time.GetUtcNow();
            var latency = _time.GetElapsedTime(started).TotalMilliseconds;
            var firstAnswer = outbound.Kind == OutboundKind.Xray && outcome == ProbeOutcome.Reached
                && (_live.Find(outbound.Name)?.LastSuccess is not { } last
                    || at - last > ProbeDefaults.FreshFor(outbound.ProbeEvery));
            var result = _live.Complete(attempt, outcome, at, latencyMilliseconds: latency);
            if (result.Warning && result.Reading is { } reading)
            {
                _logger.LogWarning(
                    "the checks of '{Outbound}' are {Health}: {Missed} of {Attempts} unanswered",
                    outbound.Name, reading.Health, reading.Missed, reading.Attempts);
            }
            else if (result.Recovered)
            {
                _logger.LogInformation("the checks of '{Outbound}' recovered", outbound.Name);
            }

            return result.CarriesChanged || (result.Accepted && firstAnswer);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Tells whether an outbound is due a probe.
    /// </summary>
    public bool IsDue(OutboundConfig outbound)
    {
        ArgumentNullException.ThrowIfNull(outbound);

        if (!outbound.IsEnabled || !outbound.XrayAllowed || outbound.Probe.Length == 0)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        var reading = _live.Find(outbound, now);
        var every = outbound.ProbeEvery > 0 ? outbound.ProbeEvery : ProbeDefaults.Every;
        if (outbound.Kind == OutboundKind.Xray && reading is { LastSuccess: null, Falls: > 0 and <= 3 })
        {
            var seconds = ProbeDefaults.MinEvery << (reading.Falls - 1);
            every = Math.Min(every, seconds);
        }

        return reading is null || now - reading.At >= TimeSpan.FromSeconds(every);
    }
}
