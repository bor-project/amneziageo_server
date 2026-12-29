using System.Threading.Channels;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Routing.Dns;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayRouteSignal
{
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);

    internal volatile string? FailedRevision;

    internal ChannelReader<bool> Changes => _changes.Reader;

    internal void Changed() => _changes.Writer.TryWrite(true);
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
                    await service.FollowAsync(stoppingToken).ConfigureAwait(false);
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
