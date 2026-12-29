using System.Threading.Channels;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Api.Clients;

internal sealed record PersonalAccessResult(AccessOutcome Outcome, int PendingLocal);

internal sealed class PersonalAccessManager : IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PersonalAccessManager> _logger;
    private readonly SubscriptionChanges? _changes;
    private readonly DelegationSignal? _delegation;
    private readonly XrayRouteSignal? _routes;
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly Channel<bool> _retry = Channel.CreateBounded<bool>(1);

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalAccessManager(
        IServiceScopeFactory scopes,
        ILogger<PersonalAccessManager> logger,
        SubscriptionChanges? changes = null,
        DelegationSignal? delegation = null,
        XrayRouteSignal? routes = null)
    {
        _scopes = scopes;
        _logger = logger;
        _changes = changes;
        _delegation = delegation;
        _routes = routes;
    }

    internal Task<PersonalAccessResult> SetDeviceAsync(
        Guid ownerId,
        Guid deviceId,
        bool allowed,
        CancellationToken ct)
    {
        var change = new PersonalChange(ownerId, AccessChange.Device, allowed, deviceId);
        return ChangeAsync(change, ct);
    }

    internal Task<PersonalAccessResult> SetEnabledAsync(
        Guid ownerId,
        bool enabled,
        CancellationToken ct)
    {
        var change = new PersonalChange(ownerId, AccessChange.Owner, enabled);
        return ChangeAsync(change, ct);
    }

    internal Task<PersonalAccessResult> SetPublishedAsync(
        Guid ownerId,
        bool published,
        CancellationToken ct)
    {
        var change = new PersonalChange(ownerId, AccessChange.Publication, published);
        return ChangeAsync(change, ct);
    }

    internal async Task<PersonalAccessResult> ReconcileAsync(Guid ownerId, CancellationToken ct)
    {
        var change = new PersonalChange(ownerId, AccessChange.Reconcile);
        using var recovery = ct.Register(ResumePending);
        var result = await ChangeAsync(change, ct).ConfigureAwait(false);
        if (_routes is not null && result.Outcome == AccessOutcome.Accepted)
        {
            var budget = TimeSpan.FromSeconds(5);
            try
            {
                await _routes.PublicationAsync(ownerId).WaitAsync(budget, ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                _logger.LogWarning(ex, "Xray routes for owner {OwnerId} are pending", ownerId);
            }
        }
        return result;

        void ResumePending()
        {
            _retry.Writer.TryWrite(true);
            _delegation?.Wake();
        }
    }

    internal ValueTask<bool> WaitAsync(CancellationToken ct) => _retry.Reader.ReadAsync(ct);

    /// <summary>
    /// Согласует групповую запись с исполнителем локальных назначений.
    /// </summary>
    internal async Task ApplyBatchAsync(
        Func<CancellationToken, Task<Guid[]>> persist,
        CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        var retry = false;
        try
        {
            var owners = await persist(ct).ConfigureAwait(false);
            if (owners.Length > 0)
            {
                _routes?.Changed();
            }
            _delegation?.Wake();
            retry = true;
            _changes?.Published();
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var profiles = scope.ServiceProvider.GetRequiredService<PersonalLocalProfiles>();
            var pending = false;
            foreach (var ownerId in owners)
            {
                var count = await RunAsync(ownerId, profiles, ct).ConfigureAwait(false);
                pending |= count > 0;
            }

            retry = pending;
        }
        finally
        {
            _writes.Release();
            if (retry)
            {
                _retry.Writer.TryWrite(true);
            }
        }
    }

    internal async Task<bool> ResumeAsync(CancellationToken ct)
    {
        var scope = _scopes.CreateAsyncScope();
        await using var disposal = scope.ConfigureAwait(false);
        var profiles = scope.ServiceProvider.GetRequiredService<PersonalLocalProfiles>();
        var owners = await profiles.PendingOwnersAsync(ct).ConfigureAwait(false);
        var pending = false;
        foreach (var owner in owners)
        {
            await _writes.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var remaining = await RunAsync(owner, profiles, ct).ConfigureAwait(false);
                pending |= remaining != 0;
            }
            finally
            {
                _writes.Release();
            }
        }

        return pending;
    }

    public void Dispose() => _writes.Dispose();

    private async Task<PersonalAccessResult> ChangeAsync(PersonalChange change, CancellationToken ct)
    {
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        var retry = true;
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var policy = scope.ServiceProvider.GetRequiredService<PersonalAccessPolicy>();
            var outcome = await policy.ApplyAsync(change, ct).ConfigureAwait(false);
            if (outcome != AccessOutcome.Accepted)
            {
                retry = false;
                return new PersonalAccessResult(outcome, 0);
            }

            _changes?.Published();
            _delegation?.Wake();
            var profiles = scope.ServiceProvider.GetRequiredService<PersonalLocalProfiles>();
            var count = change.Kind == AccessChange.Publication
                ? (await profiles.PendingAsync(change.OwnerId, ct).ConfigureAwait(false)).Length
                : await RunAsync(change.OwnerId, profiles, ct).ConfigureAwait(false);
            retry = count > 0;
            return new PersonalAccessResult(outcome, count);
        }
        finally
        {
            _writes.Release();
            if (retry)
            {
                _retry.Writer.TryWrite(true);
            }
        }
    }

    private async Task<int> RunAsync(
        Guid ownerId,
        PersonalLocalProfiles profiles,
        CancellationToken ct)
    {
        var pending = await profiles.PendingAsync(ownerId, ct).ConfigureAwait(false);
        var held = new HashSet<(Guid Device, AccessProtocol Protocol)>();
        foreach (var operation in pending.Where(item => item.Action == AssignmentAction.Revoke || item.Retiring))
        {
            if (!await TryExecuteAsync(operation, true, ct).ConfigureAwait(false))
            {
                var key = (operation.DeviceId, operation.Protocol);
                held.Add(key);
            }
        }

        foreach (var operation in pending.Where(item => item.Action != AssignmentAction.Revoke))
        {
            var key = (operation.DeviceId, operation.Protocol);
            if (!held.Contains(key))
            {
                await TryExecuteAsync(operation, false, ct).ConfigureAwait(false);
            }
        }

        var remaining = await profiles.PendingAsync(ownerId, ct).ConfigureAwait(false);
        return remaining.Length;
    }

    private async Task<bool> TryExecuteAsync(
        LocalOperation operation,
        bool release,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var scope = _scopes.CreateAsyncScope();
            await using var disposal = scope.ConfigureAwait(false);
            var services = scope.ServiceProvider;
            var local = services.GetRequiredService<PersonalLocalProfiles>();
            var provisioner = services.GetRequiredKeyedService<IPersonalProvisioner>(operation.Protocol);
            await local.ExecuteAsync(operation, provisioner, release, ct).ConfigureAwait(false);
            _changes?.Published();
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Local profile {ProfileId} generation {Generation} is pending",
                operation.ProfileId, operation.Generation);
            return false;
        }
    }
}
