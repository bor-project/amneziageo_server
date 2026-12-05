using System.Collections.Concurrent;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class FederationOperations
{
    private readonly ConcurrentDictionary<Guid, byte> _active = new();

    internal IDisposable? TryHold(Guid peerId) => _active.TryAdd(peerId, 0) ? new Hold(_active, peerId) : null;

    private sealed class Hold(ConcurrentDictionary<Guid, byte> active, Guid peerId) : IDisposable
    {
        public void Dispose() => active.TryRemove(peerId, out _);
    }
}
