using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class DelegationListener : IFederationCatalogListener
{
    private readonly DelegationSignal _signal;
    private readonly SubscriptionChanges _changes;

    /// <summary>
    /// ctor
    /// </summary>
    public DelegationListener(DelegationSignal signal, SubscriptionChanges changes)
    {
        _signal = signal;
        _changes = changes;
    }

    public void Refresh(Guid peerId, string role)
    {
        if (role == "amnezia")
        {
            _signal.Wake();
            _changes.Published();
        }
    }
}

internal sealed class DelegationGate : IDisposable
{
    private readonly SemaphoreSlim _mutex = new(1, 1);

    internal async Task RunAsync(Func<Task> work, CancellationToken ct)
    {
        await _mutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public void Dispose() => _mutex.Dispose();
}

internal sealed class DelegationSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);

    internal void Wake()
    {
        lock (_pending)
        {
            if (_pending.CurrentCount == 0)
            {
                _pending.Release();
            }
        }
    }

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _pending.WaitAsync(timeout, ct);

    public void Dispose() => _pending.Dispose();
}
