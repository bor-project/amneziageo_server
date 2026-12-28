namespace AmneziaGeo.Server.Api.Clients;

internal sealed class PersonalAccessWorker : BackgroundService
{
    private readonly PersonalAccessManager _manager;
    private readonly ILogger<PersonalAccessWorker> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAccessWorker(
        PersonalAccessManager manager,
        ILogger<PersonalAccessWorker> logger)
    {
        _manager = manager;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await _manager.ResumeAsync(stoppingToken).ConfigureAwait(false))
                {
                    seconds = 0;
                    await _manager.WaitAsync(stoppingToken).ConfigureAwait(false);
                    continue;
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Local profile reconciliation failed");
            }

            var next = seconds == 0 ? 2 : seconds * 2;
            seconds = Math.Min(60, next);
            var delay = TimeSpan.FromSeconds(seconds);
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
        }
    }
}
