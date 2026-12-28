namespace AmneziaGeo.Server.Api.Diagnostics;

internal sealed record BootStatus(string State, string Current, string Next, string Target, string[] Reasons,
    string[] Plan, bool CanRepair, string Step, string Error)
{
    internal static BootStatus Unavailable(string reason) =>
        new("unavailable", "", "", "", [reason], [], false, "", "");

    internal bool Confirms(BootRepair request) =>
        CanRepair && State is "bootRisk" or "vpnRisk"
        && Target is { Length: > 0 and <= 128 } && char.IsAsciiDigit(Target[0])
        && Target.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_')
        && Plan.Length > 0 && Plan.All(IsAction) && request.Target == Target
        && request.Plan is not null && request.Plan.SequenceEqual(Plan);

    internal static bool IsAction(string action) => action is "updateModule" or "configurePackages"
        or "buildModule" or "rebuildInitrd" or "updateGrub" or "recheck";
}

internal sealed class BootHealth
{
    private readonly IBootTool _tool;
    private readonly TimeProvider _time;
    private readonly ILogger<BootHealth> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile BootStatus? _status;
    private DateTimeOffset _checked;
    private DateTimeOffset _refreshed;
    private DateTimeOffset _started;

    /// <summary>
    /// ctor
    /// </summary>
    public BootHealth(
        IBootTool tool,
        TimeProvider time,
        ILogger<BootHealth> logger)
    {
        _tool = tool;
        _time = time;
        _logger = logger;
    }

    internal async Task<BootStatus> ReadAsync(bool refresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            if (_status is { State: "repairing" } active)
            {
                return now - _started >= TimeSpan.FromMinutes(30) ? active with { Error = "timeout" } : active;
            }

            var lifetime = _status?.State switch
            {
                "updating" => TimeSpan.FromSeconds(2),
                "ready" => TimeSpan.FromMinutes(2),
                "unknown" or "unavailable" => TimeSpan.FromMinutes(1),
                _ => TimeSpan.FromSeconds(15),
            };
            if (_status is not null && (refresh ? now - _refreshed < TimeSpan.FromSeconds(2) : now - _checked < lifetime))
            {
                return _status;
            }

            var mode = refresh ? BootCheckMode.Full : BootCheckMode.Cached;
            var current = await CheckAsync(mode).ConfigureAwait(false);
            if (refresh)
            {
                _refreshed = _time.GetUtcNow();
            }
            else if (current.State != "ready" && _status is { Error.Length: > 0 } previous
                && current.Target == previous.Target)
            {
                current = current with { Error = previous.Error };
            }

            return Remember(current);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<(BootStatus? Status, string Error)> StartAsync(
        BootRepair request,
        string user,
        CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return (null, "busy");
        }

        try
        {
            if (_status?.State == "repairing")
            {
                return (null, "busy");
            }

            var current = await CheckAsync(BootCheckMode.Full).ConfigureAwait(false);
            Remember(current);
            if (current.State == "updating")
            {
                return (null, "busy");
            }

            if (!current.Confirms(request))
            {
                return (null, "planChanged");
            }

            ct.ThrowIfCancellationRequested();
            _started = _time.GetUtcNow();
            var active = current with { State = "repairing", CanRepair = false, Error = "" };
            _status = active;
            var plan = string.Join(',', active.Plan);
            _logger.LogInformation("Boot repair for {Kernel} started by {User}: {Plan}", active.Target, user, plan);
            _ = RepairAsync(active);
            return (active, "");
        }
        finally
        {
            _gate.Release();
        }
    }

    private BootStatus Remember(BootStatus status)
    {
        _status = status;
        _checked = _time.GetUtcNow();
        return status;
    }

    private async Task<BootStatus> CheckAsync(BootCheckMode mode)
    {
        try
        {
            return await _tool.CheckAsync(mode).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Host boot check failed");
            var reason = ex is OperationCanceledException ? "timeout" : "checkFailed";
            return BootStatus.Unavailable(reason);
        }
    }

    private async Task RepairAsync(BootStatus active)
    {
        var error = "repairFailed";
        try
        {
            error = await _tool.RepairAsync(active, step => _status = active with { Step = step }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Host boot repair failed for {Kernel}", active.Target);
        }

        _status = active with { Step = "recheck" };
        var current = await CheckAsync(BootCheckMode.Full).ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _refreshed = default;
            var result = current with { Error = error };
            Remember(result);
            _logger.LogInformation("Boot repair for {Kernel} finished with status {State} and error {Error}",
                active.Target, current.State, error);
        }
        finally
        {
            _gate.Release();
        }
    }
}
