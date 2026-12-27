using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Subscriptions;
using Grpc.Core;

namespace AmneziaGeo.Server.Api.Xray;

internal interface IXrayActivity
{
    Task<XrayActivity> ReadActivityAsync(CancellationToken ct);
}

internal sealed record XrayActivity(string CoreState, int RunningInbounds);

internal sealed class NativeXrayRuntime : BackgroundService, IXrayActivity
{
    private readonly NativeXrayCore _core;
    private readonly NativeXrayStore _store;
    private readonly LocalComponents _local;
    private readonly ILogger<NativeXrayRuntime> _logger;
    private readonly ServiceChanges? _services;
    private readonly SubscriptionChanges? _subscriptions;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile NativeXrayState? _current;
    private NativeXrayUsage _usage = NativeXrayUsage.Empty;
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
        NativeXrayCore core,
        NativeXrayStore store,
        LocalComponents local,
        ILogger<NativeXrayRuntime> logger,
        ServiceChanges? services = null,
        SubscriptionChanges? subscriptions = null)
    {
        _core = core;
        _store = store;
        _local = local;
        _logger = logger;
        _services = services;
        _subscriptions = subscriptions;
    }

    public string CoreState => _core.State;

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
        XrayRouteQuestion? probe = null) where T : class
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
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var validation = next.Build(_core.Port, now, includeDisabled: true);
            if (validation is not null)
            {
                await _core.ValidateAsync(validation, finish.Token).ConfigureAwait(false);
            }

            var before = _applied;
            try
            {
                await ApplyAsync(next, now, finish.Token).ConfigureAwait(false);
                if (probe is not null)
                {
                    var answer = await _core.TestAsync(probe, finish.Token).ConfigureAwait(false);
                    if (answer.Outbound != XrayRouteBuilder.Block)
                    {
                        throw new XrayFailure("xray-routing-unconfirmed");
                    }
                }
                await _store.SaveAsync(next, finish.Token).ConfigureAwait(false);
                _current = next;
                _active = Active(next, now);
                return result;
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                _logger.LogWarning(ex, "Could not apply the Xray revision");
                if (_applied != before || before is not null && !_core.Running)
                {
                    await RestoreAsync(before).ConfigureAwait(false);
                }
                throw;
            }
        }
        catch (Exception ex) when (Recoverable(ex) && !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Rejected the Xray change");
            var code = ex is XrayFailure failure ? failure.Code : "xray-core-failed";
            return new XrayChange<T>(XrayChangeState.Rejected, Code: code);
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
            return await _core.TestAsync(question, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<NativeXrayState> CurrentAsync(CancellationToken ct)
    {
        _current ??= await _store.LoadAsync(ct).ConfigureAwait(false);
        return _current;
    }

    private async Task RefreshAsync(CancellationToken ct, bool reconcile = true)
    {
        var current = await CurrentAsync(ct).ConfigureAwait(false);
        if (!_local.Roles.Amnezia)
        {
            if (_core.Running)
            {
                await _core.DisposeAsync().ConfigureAwait(false);
                _applied = null;
                _usage = NativeXrayUsage.Empty;
            }
            return;
        }

        if (current.Inbounds.Count == 0 && !_core.Running)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_core.Running && current.Clients.Count > 0)
        {
            var addresses = current.Clients.Any(client => client.Policy.IpLimit > 0);
            var sample = await _core.UsageAsync(addresses, ct).ConfigureAwait(false);
            var next = current.Copy();
            if (sample.Update(next, _usage, now))
            {
                await _store.SaveAsync(next, ct).ConfigureAwait(false);
                _current = next;
                current = next;
            }
            _usage = sample;
        }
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

    private async Task ApplyAsync(NativeXrayState state, long now, CancellationToken ct)
    {
        var body = state.Build(_core.Port, now);
        if (body == _applied && (body is null || _core.Running))
        {
            return;
        }
        _usage = NativeXrayUsage.Empty;
        await _core.RestartAsync(body, ct).ConfigureAwait(false);
        _applied = body;
    }

    private async Task RestoreAsync(string? before)
    {
        try
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _usage = NativeXrayUsage.Empty;
            await _core.RestartAsync(before, recovery.Token).ConfigureAwait(false);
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
                await _core.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private static bool Recoverable(Exception ex) =>
        ex is XrayFailure or IOException or OperationCanceledException or RpcException or System.Net.Sockets.SocketException;
}
