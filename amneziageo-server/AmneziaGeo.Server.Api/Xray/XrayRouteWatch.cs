using System.Threading.Channels;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Routing.Dns;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class XrayRouteSignal
{
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);

    internal ChannelReader<bool> Changes => _changes.Reader;

    internal void Changed() => _changes.Writer.TryWrite(true);
}

internal sealed class XrayRouteWatch : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly RoutePlans _plans;
    private readonly DnsState _dns;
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
        ILogger<XrayRouteWatch> logger)
    {
        _scopes = scopes;
        _plans = plans;
        _dns = dns;
        _signal = signal;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _plans.Kept += _signal.Changed;
        _dns.Changed += _signal.Changed;
        _signal.Changed();
        try
        {
            await foreach (var _ in _signal.Changes.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    var scope = _scopes.CreateAsyncScope();
                    await using var disposal = scope.ConfigureAwait(false);
                    var service = scope.ServiceProvider.GetRequiredService<XrayRouteService>();
                    await service.FollowAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is XrayFailure or InvalidOperationException or IOException)
                {
                    _logger.LogWarning(ex, "Could not update 3X-UI routing");
                }
            }
        }
        finally
        {
            _plans.Kept -= _signal.Changed;
            _dns.Changed -= _signal.Changed;
        }
    }
}
