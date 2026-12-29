using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class NativeXrayRuntime
{
    /// <summary>
    /// Согласует назначение счётчиков с работающим ядром.
    /// </summary>
    internal async Task<T> AdoptAsync<T>(
        AppDbContext db,
        Func<NativeXrayState, Task<T>> save,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RefreshAsync(ct, reconcile: false).ConfigureAwait(false);
            var current = await CurrentAsync(ct).ConfigureAwait(false);
            var next = current.Copy();
            var before = _applied;
            var applying = false;
            try
            {
                var result = await db.AloneAsync(async () =>
                {
                    var receipt = await save(next).ConfigureAwait(false);
                    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var body = Build(next, now);
                    if (body != before)
                    {
                        if (body is not null)
                        {
                            await _core.ValidateAsync(body, ct).ConfigureAwait(false);
                        }
                        applying = true;
                        await ApplyAsync(body, null, ct).ConfigureAwait(false);
                    }
                    return receipt;
                }, ct).ConfigureAwait(false);
                _current = next;
                return result;
            }
            catch (Exception ex) when (applying)
            {
                _logger.LogWarning(ex, "Rolling back Xray profile assignment");
                await RestoreAsync(before, null).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
