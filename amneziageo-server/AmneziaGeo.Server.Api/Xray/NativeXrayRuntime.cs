using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Grpc.Core;
using AmneziaGeo.Server.Api.Traffic;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayActivity
{
    Task<XrayActivity> ReadActivityAsync(CancellationToken ct);
}

internal sealed record XrayActivity(string CoreState, int RunningInbounds);

internal sealed partial class NativeXrayRuntime : BackgroundService, IXrayActivity, IXrayTrafficLimits
{
    private readonly IXrayCoreProcess _core;
    private readonly NativeXrayStore _store;
    private readonly LocalComponents _local;
    private readonly ILogger<NativeXrayRuntime> _logger;
    private readonly ServiceChanges? _services;
    private readonly SubscriptionChanges? _subscriptions;
    private readonly XrayDnsAdapter? _resolver;
    private readonly XrayStandIns? _standIns;
    private XrayStandInRelay? _relay;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile NativeXrayState? _current;
    private NativeXrayUsage _usage = NativeXrayUsage.Empty;
    private volatile IReadOnlyDictionary<Guid, XrayCounter> _counters = new Dictionary<Guid, XrayCounter>();

    internal IReadOnlyDictionary<Guid, XrayCounter> Counters => _counters;
    private XrayRateRoutes? _rates;
    private bool _initializedRates;
    private string? _applied;
    private HashSet<Guid> _active = [];
    private int _reported;

    private int RunningInbounds => _core.Running && _current is { } state
        ? state.Inbounds.Count(one => one.Enabled)
        : 0;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXrayRuntime(
        IXrayCoreProcess core,
        NativeXrayStore store,
        LocalComponents local,
        ILogger<NativeXrayRuntime> logger,
        ServiceChanges? services = null,
        SubscriptionChanges? subscriptions = null,
        XrayDnsAdapter? resolver = null,
        XrayStandIns? standIns = null)
    {
        _core = core;
        _store = store;
        _local = local;
        _logger = logger;
        _services = services;
        _subscriptions = subscriptions;
        _resolver = resolver;
        _standIns = standIns;
    }

    public string CoreState => _core.State;

    async Task<bool> IXrayTrafficLimits.ApplyAsync(
        IReadOnlyDictionary<Guid, ProfileRate> limits,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_rates is null && limits.Count == 0)
            {
                return true;
            }
            if (!_local.Roles.Amnezia || limits.Any(row => row.Key == Guid.Empty
                || row.Value.Upload < 0 || row.Value.Download < 0))
            {
                return false;
            }
            var state = await CurrentAsync(ct).ConfigureAwait(false);
            if (limits.Count > 0)
            {
                var known = state.Clients.Where(row => row.Bindings is not null)
                    .SelectMany(row => row.Bindings!.Values).Select(row => row.Id).ToHashSet();
                if (!known.IsSupersetOf(limits.Keys))
                {
                    return false;
                }
            }

            if (_rates?.Update(limits) == true)
            {
                if (!_core.Running)
                {
                    await RefreshAsync(ct).ConfigureAwait(false);
                }
                return true;
            }

            await ReplaceLimitsAsync(state, limits, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (Recoverable(ex) && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not update Xray traffic limits");
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ReplaceLimitsAsync(
        NativeXrayState state,
        IReadOnlyDictionary<Guid, ProfileRate> limits,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        state = await MeasureAsync(state, now, ct).ConfigureAwait(false);
        var next = limits.Count == 0 ? null : new XrayRateRoutes(limits, _logger);
        try
        {
            var document = WithStandIns(state, now, false);
            var body = next is null ? document : next.Build(document, state.Clients);
            var before = _applied;
            if (body != before && body is not null)
            {
                await _core.ValidateAsync(body, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            try
            {
                await ApplyAsync(body, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                _logger.LogWarning(ex, "Could not activate Xray traffic limits");
                await RestoreAsync(before, null).ConfigureAwait(false);
                throw;
            }
            var previous = _rates;
            _rates = next;
            next = null;
            previous?.Dispose();
            _active = Active(state, now);
        }
        finally
        {
            next?.Dispose();
        }
    }

    public async Task<XrayActivity> ReadActivityAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return new XrayActivity(CoreState, RunningInbounds);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<NativeXrayState> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await CurrentAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<XrayChange<T>> ChangeAsync<T>(
        Func<NativeXrayState, XrayChange<T>> change,
        CancellationToken ct,
        XrayRouteQuestion? probe = null,
        Action<AppDbContext, T?>? stage = null) where T : class
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_local.Roles.Amnezia)
            {
                throw new XrayFailure("xray-read-only");
            }
            await RefreshAsync(ct, reconcile: false).ConfigureAwait(false);
            var state = await CurrentAsync(ct).ConfigureAwait(false);
            var next = state.Copy();
            var result = change(next);
            if (result.State != XrayChangeState.Recorded)
            {
                return result;
            }

            ct.ThrowIfCancellationRequested();
            using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await _store.PrepareAdmissionsAsync(_admissions!, state, next, finish.Token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var validation = Build(next, now, includeDisabled: true);
            if (validation is not null)
            {
                await _core.ValidateAsync(validation, finish.Token).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            var before = _applied;
            var active = Active(next, now);
            var body = Build(next, now);
            var update = NativeXrayRuleUpdate.Prepare(_core, before, body, probe);
            try
            {
                await ApplyAsync(body, update, finish.Token).ConfigureAwait(false);
                if (probe is not null)
                {
                    await ConfirmAsync(probe, finish.Token).ConfigureAwait(false);
                }
                await PersistAsync(next, finish.Token, db => stage?.Invoke(db, result.Value)).ConfigureAwait(false);
                _active = active;
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not apply the Xray revision");
                if (ReferenceEquals(_current, state)
                    && (update is not null || _applied != before || before is not null && !_core.Running))
                {
                    await RestoreAsync(before, update).ConfigureAwait(false);
                }
                throw;
            }
        }
        catch (Exception ex) when (Recoverable(ex) && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Rejected the Xray change");
            var code = ex is XrayFailure failure ? failure.Code : "xray-core-failed";
            var outcome = code == "xray-revision" ? XrayChangeState.Conflict : XrayChangeState.Rejected;
            return new XrayChange<T>(outcome, Code: code);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<XrayRouteResult> TestAsync(
        string panelId,
        XrayRouteQuestion question,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await CurrentAsync(ct).ConfigureAwait(false);
            if (panelId != current.PanelId)
            {
                throw new XrayFailure("xray-panel-changed");
            }
            var query = NativeXrayBinding.ResolveProbe(current, question);
            var result = await _core.TestAsync(query, ct).ConfigureAwait(false);
            var exit = _rates?.ReturnProbe(query, result);
            return exit is null ? result : await _core.TestAsync(exit, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? Build(NativeXrayState state, long now, bool includeDisabled = false)
    {
        var document = WithStandIns(state, now, includeDisabled);
        return _rates is null ? document : _rates.Build(document, state.Clients);
    }

    private string? WithStandIns(
        NativeXrayState state,
        long now,
        bool includeDisabled)
    {
        var admissions = _admissions ?? throw new XrayFailure("xray-settings");
        var document = state.Build(_core.Port, now, includeDisabled, admissions);
        if (_standIns is null || document is null)
        {
            return document;
        }
        if (_relay is null && document.Contains(XrayStandIns.Marker, StringComparison.Ordinal))
        {
            _relay = new XrayStandInRelay(_standIns, _logger, SelectAsync);
        }
        return _relay?.Build(document) ?? document;

        Task<XrayRouteResult> SelectAsync(XrayRouteQuestion question, CancellationToken ct)
        {
            var panel = _current?.PanelId ?? throw new XrayFailure("xray-routing-core");
            return TestAsync(panel, question, ct);
        }
    }

    private async Task<NativeXrayState> CurrentAsync(CancellationToken ct)
    {
        if (_current is null)
        {
            var state = await _store.LoadAsync(ct).ConfigureAwait(false);
            if (XrayRouteDns.Owned(state.Template))
            {
                var resolver = _resolver?.Endpoint ?? throw new XrayFailure("resolver-unavailable");
                XrayRouteDns.Bind(state.Template, resolver);
            }
            _current = state;
            _admissions = null;
        }
        _admissions ??= await _store.ReadAdmissionsAsync(ct).ConfigureAwait(false);
        if (!_initializedRates && _local.Roles.Amnezia)
        {
            if (_current.Clients.Any(row => row.Bindings is { Count: > 0 }))
            {
                var now = DateTimeOffset.UtcNow;
                var limits = await _store.ReadLimitsAsync(now, ct).ConfigureAwait(false);
                _rates = limits.Count == 0 ? null : new XrayRateRoutes(limits, _logger);
            }
            _initializedRates = true;
        }
        return _current;
    }

    private async Task PersistAsync(
        NativeXrayState state,
        CancellationToken ct,
        Action<AppDbContext>? stage = null,
        bool usageOnly = false)
    {
        try
        {
            if (usageOnly)
            {
                await _store.SaveUsageAsync(state, ct).ConfigureAwait(false);
            }
            else
            {
                await _store.SaveAsync(state, ct, stage).ConfigureAwait(false);
            }
            _current = state;
        }
        catch (XrayFailure ex) when (ex.Code == "xray-revision")
        {
            _logger.LogWarning(ex, "Reloading the committed Xray revision");
            ClearRates();
            _current = null;
            _applied = null;
            _active = [];
            _usage = NativeXrayUsage.Empty;
            await _core.DisposeAsync().ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var stored = await CurrentAsync(timeout.Token).ConfigureAwait(false);
            if (_local.Roles.Amnezia)
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await ApplyAsync(stored, now, timeout.Token).ConfigureAwait(false);
                _active = Active(stored, now);
            }
            throw;
        }
    }

    private async Task<NativeXrayState> MeasureAsync(
        NativeXrayState current,
        long now,
        CancellationToken ct,
        bool stopping = false)
    {
        if (!_core.Running || current.Clients.Count == 0)
        {
            return current;
        }

        var addresses = current.Clients.Any(client => client.Policy.IpLimit > 0);
        var sample = await _core.UsageAsync(addresses, ct).ConfigureAwait(false);
        var next = current.Copy();
        if (sample.Update(next, _usage, now))
        {
            if (stopping)
            {
                await _store.SaveUsageAsync(next, ct).ConfigureAwait(false);
                _current = next;
            }
            else
            {
                await PersistAsync(next, ct, usageOnly: true).ConfigureAwait(false);
            }
            current = next;
        }
        _usage = sample.RetainMissing(_usage);
        _counters = XrayCounter.Capture(current, sample, now);
        return current;
    }

    private async Task RefreshAsync(CancellationToken ct, bool reconcile = true)
    {
        var current = await CurrentAsync(ct).ConfigureAwait(false);
        if (!_local.Roles.Amnezia)
        {
            if (_core.Running)
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
            return;
        }

        if (current.Inbounds.Count == 0 && !_core.Running)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        current = await MeasureAsync(current, now, ct).ConfigureAwait(false);
        if (!reconcile)
        {
            return;
        }

        var active = Active(current, now);
        var changed = !_active.SetEquals(active);
        if (changed || !_core.Running && current.Inbounds.Any(one => one.Enabled))
        {
            await ApplyAsync(current, now, ct).ConfigureAwait(false);
            _active = active;
            if (changed)
            {
                _subscriptions?.Published();
            }
        }
    }

    private static HashSet<Guid> Active(NativeXrayState state, long now) =>
        [.. state.Clients.Where(client => NativeXrayClients.IsActive(client, now)).Select(client => client.Credential)];

    private async Task ConfirmAsync(XrayRouteQuestion probe, CancellationToken ct)
    {
        var question = probe with { OutboundOnly = true };
        var answer = await _core.TestAsync(question, ct).ConfigureAwait(false);
        if (!answer.Matched || answer.Outbound != XrayRouteBuilder.Probe)
        {
            throw new XrayFailure("xray-routing-unconfirmed");
        }
    }

    private Task ApplyAsync(NativeXrayState state, long now, CancellationToken ct)
    {
        var body = Build(state, now);
        return ApplyAsync(body, null, ct);
    }

    private async Task ApplyAsync(
        string? body,
        NativeXrayRuleUpdate? update,
        CancellationToken ct)
    {
        if (body == _applied && (body is null || _core.Running))
        {
            return;
        }
        if (update is not null)
        {
            await update.Updater.ReplaceRulesAsync(update.Next, ct).ConfigureAwait(false);
        }
        else if (!await TryRemoveUserAsync(body, ct).ConfigureAwait(false))
        {
            _usage = NativeXrayUsage.Empty;
            await _core.RestartAsync(body, ct).ConfigureAwait(false);
        }
        _applied = body;
    }

    private async Task<bool> TryRemoveUserAsync(string? body, CancellationToken ct)
    {
        if (_core is not IXrayUserRemover remover || !_core.Running || _applied is null || body is null)
        {
            return false;
        }
        var removal = NativeXrayRemoval.Prepare(_applied, body);
        if (removal is null)
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var version = await _core.VersionAsync(timeout.Token).ConfigureAwait(false);
            if (version is not ("26.12.22" or "26.12.31"))
            {
                return false;
            }
            await remover.RemoveUserAsync(removal.Tag, removal.Email, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            _logger.LogWarning(ex, "Reloading Xray after an unconfirmed user removal");
            return false;
        }
    }

    private async Task RestoreAsync(string? before, NativeXrayRuleUpdate? update)
    {
        var limit = TimeSpan.FromSeconds(10);
        if (update is not null && _core.Running)
        {
            try
            {
                using var rollback = new CancellationTokenSource(limit);
                await update.Updater.ReplaceRulesAsync(update.Previous, rollback.Token).ConfigureAwait(false);
                await ConfirmAsync(update.PreviousProbe, rollback.Token).ConfigureAwait(false);
                _applied = before;
                return;
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                _logger.LogWarning(ex, "Could not roll back the Xray rules in place");
            }
        }

        try
        {
            using var recovery = new CancellationTokenSource(limit);
            _usage = NativeXrayUsage.Empty;
            await _core.RestartAsync(before, recovery.Token).ConfigureAwait(false);
            if (update is not null)
            {
                await ConfirmAsync(update.PreviousProbe, recovery.Token).ConfigureAwait(false);
            }
            _applied = before;
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            _logger.LogError(ex, "Could not restore the last Xray revision");
            throw new XrayFailure("xray-routing-recovery");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                await _gate.WaitAsync(stoppingToken).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await RefreshAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (Recoverable(ex) && !stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not synchronise Xray-core");
                }
                finally
                {
                    _gate.Release();
                }
                var running = RunningInbounds;
                if (_reported != running)
                {
                    _reported = running;
                    _ = _services?.Request(ServiceChanges.Subscriptions);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            if (_current is { } current && _core.Running)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await MeasureAsync(current, now, timeout.Token, stopping: true).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            if (ex is XrayFailure { Code: "xray-revision" })
            {
                _current = null;
                _active = [];
            }
            _logger.LogWarning(ex, "Could not save final Xray usage");
        }
        finally
        {
            ClearRates();
            await _core.DisposeAsync().ConfigureAwait(false);
            _applied = null;
            _usage = NativeXrayUsage.Empty;
        }
    }

    private void ClearRates()
    {
        _rates?.Dispose();
        _rates = null;
        _initializedRates = false;
    }

    public override void Dispose()
    {
        base.Dispose();
        _relay?.Dispose();
        ClearRates();
    }

    private static bool Recoverable(Exception ex) =>
        ex is XrayFailure or IOException or OperationCanceledException or RpcException or System.Net.Sockets.SocketException;
}
