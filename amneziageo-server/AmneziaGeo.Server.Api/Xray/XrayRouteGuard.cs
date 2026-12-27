using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Dal;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed partial class XrayRouteService
{
    public async Task<T> SaveAsync<T>(
        Func<Task<T>> save,
        Func<T, bool> changed,
        CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var managed = await _db.XrayInterfaces.AsNoTracking().AnyAsync(row => row.Managed && row.InboundId.HasValue, ct)
                .ConfigureAwait(false);
            if (!managed)
            {
                return await save().ConfigureAwait(false);
            }

            var template = await _engine.ReadAsync(ct).ConfigureAwait(false);
            if (!template.RoutingEnabled)
            {
                return await save().ConfigureAwait(false);
            }

            var inventory = await _interfaces.ReadInterfacesAsync(false, ct).ConfigureAwait(false);
            EnsurePanel(template, inventory.PanelId);
            var active = await ActiveAsync(inventory, ct).ConfigureAwait(false);
            if (active.Length == 0)
            {
                return await save().ConfigureAwait(false);
            }

            async Task<T> ValidateAsync()
            {
                var before = await BuildAsync(template, active, true, ct).ConfigureAwait(false);
                var result = await save().ConfigureAwait(false);
                if (!changed(result))
                {
                    return result;
                }
                var after = await BuildAsync(template, active, true, ct).ConfigureAwait(false);
                var issue = after.Preview.Issues.FirstOrDefault(item =>
                    item.Blocking && !before.Preview.Issues.Contains(item));
                if (issue is not null)
                {
                    var failure = new RouteWriteFailure("xray-routing-incompatible",
                        "The rule is incompatible with Xray routing.", issue.Rule, issue.Code, issue.Detail);
                    throw new RouteWriteRejected(failure);
                }
                ct.ThrowIfCancellationRequested();
                return result;
            }

            var saved = await _db.AloneAsync(ValidateAsync, ct).ConfigureAwait(false);
            if (changed(saved))
            {
                _signal.Changed();
            }
            return saved;
        }
        catch (XrayFailure ex)
        {
            _logger.LogWarning(ex, "Could not check the proposed Xray rules");
            var failure = new RouteWriteFailure("xray-routing-unconfirmed",
                "Xray could not verify the proposed rules.", null, ex.Code, string.Empty);
            throw new RouteWriteRejected(failure);
        }
        finally
        {
            _writes.Release();
        }
    }
}
