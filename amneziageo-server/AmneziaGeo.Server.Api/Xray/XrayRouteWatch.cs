using System.Threading.Channels;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayRouteSignal
{
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);

    private readonly StandInBook? _book;
    private readonly SubscriptionChanges? _subscriptions;
    private readonly Lock _sync = new();
    private readonly Dictionary<Guid, Activation> _pending = [];

    /// <summary>
    /// ctor
    /// </summary>
    public XrayRouteSignal(StandInBook? book = null, SubscriptionChanges? subscriptions = null)
    {
        _book = book;
        _subscriptions = subscriptions;
    }

    internal volatile string? FailedRevision;

    internal ChannelReader<bool> Changes => _changes.Reader;

    internal void Changed() => _changes.Writer.TryWrite(true);

    internal async Task ConfirmProfileAsync(
        Guid profile,
        Guid owner,
        long? template,
        Func<Task> confirm)
    {
        var templateId = template ?? 0;
        if (_book?.ForTemplate(templateId) is null)
        {
            await confirm().ConfigureAwait(false);
            Changed();
            return;
        }

        var activation = new Activation(owner);
        lock (_sync)
        {
            if (_pending.Remove(profile, out var previous))
            {
                previous.Completion.TrySetResult();
            }
            _pending[profile] = activation;
        }

        var committed = false;
        try
        {
            await confirm().ConfigureAwait(false);
            committed = true;
        }
        finally
        {
            lock (_sync)
            {
                activation.Committed = committed;
                if (!committed)
                {
                    Release(profile, activation);
                }
            }
        }
        Changed();
    }

    internal bool Pending(Guid profile)
    {
        lock (_sync)
        {
            return _pending.ContainsKey(profile);
        }
    }

    internal Task PublicationAsync(Guid owner)
    {
        lock (_sync)
        {
            var tasks = _pending.Values.Where(item => item.Owner == owner).Select(item => item.Completion.Task);
            return Task.WhenAll(tasks);
        }
    }

    internal async Task ApplyAsync(Func<CancellationToken, Task<bool>> apply, CancellationToken ct)
    {
        var batch = Capture();
        var applied = false;
        try
        {
            applied = await apply(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                foreach (var (profile, activation) in batch)
                {
                    if (applied)
                    {
                        Release(profile, activation);
                    }
                    else
                    {
                        activation.Completion.TrySetResult();
                    }
                }
            }
            if (applied && batch.Length > 0)
            {
                _subscriptions?.Published();
            }
        }
    }

    private KeyValuePair<Guid, Activation>[] Capture()
    {
        lock (_sync)
        {
            return [.. _pending.Where(item => item.Value.Committed)];
        }
    }

    private void Release(Guid profile, Activation activation)
    {
        if (_pending.GetValueOrDefault(profile) == activation)
        {
            _pending.Remove(profile);
        }
        activation.Completion.TrySetResult();
    }

    private sealed record Activation(Guid Owner)
    {
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Committed { get; set; }
    }
}

internal sealed class XrayRouteWatch : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly RoutePlans _plans;
    private readonly DnsState _dns;
    private readonly StandInBook? _book;
    private readonly XrayRouteSignal _signal;
    private readonly ILogger<XrayRouteWatch> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayRouteWatch(
        IServiceScopeFactory scopes,
        RoutePlans plans,
        DnsState dns,
        XrayRouteSignal signal,
        ILogger<XrayRouteWatch> logger,
        StandInBook? book = null)
    {
        _scopes = scopes;
        _plans = plans;
        _dns = dns;
        _book = book;
        _signal = signal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _plans.Kept += _signal.Changed;
        _dns.Changed += _signal.Changed;
        if (_book is not null)
        {
            _book.Stirred += _signal.Changed;
        }
        _signal.Changed();
        try
        {
            var seconds = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                await WaitAsync(seconds, stoppingToken).ConfigureAwait(false);
                try
                {
                    var scope = _scopes.CreateAsyncScope();
                    await using var disposal = scope.ConfigureAwait(false);
                    var service = scope.ServiceProvider.GetRequiredService<XrayRouteService>();
                    await _signal.ApplyAsync(service.FollowAsync, stoppingToken).ConfigureAwait(false);
                    seconds = 0;
                }
                catch (Exception ex) when (ex is XrayFailure or InvalidOperationException or IOException
                    or System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
                {
                    var next = seconds == 0 ? 2 : seconds * 2;
                    seconds = Math.Min(next, 60);
                    _logger.LogWarning(ex, "Retrying Xray routing in {Seconds} seconds", seconds);
                }
            }
        }
        finally
        {
            _plans.Kept -= _signal.Changed;
            _dns.Changed -= _signal.Changed;
            if (_book is not null)
            {
                _book.Stirred -= _signal.Changed;
            }
        }
    }

    private async Task WaitAsync(int seconds, CancellationToken stoppingToken)
    {
        if (seconds == 0)
        {
            await _signal.Changes.ReadAsync(stoppingToken).ConfigureAwait(false);
            return;
        }
        using var delay = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var interval = TimeSpan.FromSeconds(seconds);
        delay.CancelAfter(interval);
        try
        {
            await _signal.Changes.ReadAsync(delay.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
        }
    }
}
