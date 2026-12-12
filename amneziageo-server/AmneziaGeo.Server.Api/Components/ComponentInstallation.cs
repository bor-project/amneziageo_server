using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Firewall;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Firewall;

namespace AmneziaGeo.Server.Api.Components;

internal sealed partial class ComponentRuntime
{
    internal async Task<ComponentStatus> InstallAsync(string role, bool installed, IServiceProvider services, CancellationToken ct)
    {
        await _changes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = (await ReadAsync(ct).ConfigureAwait(false)).Of(role);
            if (current.Kind is "package" or "docker")
            {
                throw new ComponentChangeException("A standalone installation manages this role");
            }

            if (current.Installed == installed)
            {
                return current;
            }

            var before = _local.Roles;
            var after = before.With(role, installed);
            var savedUpdates = role == "updates"
                ? await services.GetRequiredService<ClientUpdateStore>().ReadAsync(ct).ConfigureAwait(false)
                : null;
            var vpnRunning = services.GetRequiredService<EndpointRuntime>().Running;
            var firewall = services.GetRequiredService<FirewallApplier>();
            var plan = await firewall.PlanAsync(ct).ConfigureAwait(false);
            var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var changedPlan = default(FirewallPlan);
            ct.ThrowIfCancellationRequested();
            try
            {
                _local.Set(after, savedUpdates);
                await ApplyAsync(services, role, installed, savedUpdates, stopping).ConfigureAwait(false);
                changedPlan = await firewall.PlanAsync(stopping).ConfigureAwait(false);
                var result = await firewall.SettleAsync(plan, stopping).ConfigureAwait(false);
                if (!result.IsDone)
                {
                    throw new ComponentChangeException("The firewall refused the new ports");
                }

                _local.Save(after);
            }
            catch (Exception ex)
            {
                var log = services.GetRequiredService<ILogger<ComponentRuntime>>();
                log.LogWarning(ex, "Local component {Role} could not be changed", role);
                _local.Set(before, savedUpdates);
                try
                {
                    await ApplyAsync(services, role, vpnRunning, savedUpdates, stopping).ConfigureAwait(false);
                    await firewall.SettleAsync(changedPlan, stopping).ConfigureAwait(false);
                }
                catch (Exception rollback)
                {
                    log.LogError(rollback, "Failed to restore component {Role}", role);
                }

                _ = services.GetService<ServiceChanges>()?.Request(ServiceChanges.Installation);
                throw new ComponentChangeException("Local component change failed", ex);
            }

            return _local.Catalog.Of(role);
        }
        finally
        {
            _changes.Release();
        }
    }

    private static async Task ApplyAsync(IServiceProvider services, string role, bool vpnRunning,
        ClientUpdateSettings? savedUpdates, CancellationToken ct)
    {
        if (role == "amnezia")
        {
            var status = await services.GetRequiredService<AwgLifecycle>().SetAsync(vpnRunning,
                services.GetRequiredService<ConfigStore>(), services.GetRequiredService<ClientStore>(),
                services, ct, ct).ConfigureAwait(false);
            if (!status.Settled || status.Running != vpnRunning)
            {
                throw new ComponentChangeException("The VPN interfaces did not reach the requested state");
            }

            await services.GetRequiredService<ServiceServer>().SettleAsync(ct).ConfigureAwait(false);
            return;
        }

        var endpoints = services.GetRequiredService<ServiceServer>();
        var subscriptions = services.GetRequiredService<SubscriptionServer>();
        var releases = services.GetRequiredService<ClientUpdateServer>();
        if (role == "proxy")
        {
            await releases.ReleaseSharedAsync(ct).ConfigureAwait(false);
            await endpoints.PrepareUdpAsync(ct).ConfigureAwait(false);
            await endpoints.SettleAsync(ct).ConfigureAwait(false);
            Check(await releases.ApplyAsync(services.GetRequiredService<ClientUpdateState>().Current, ct).ConfigureAwait(false));
            if (services.GetRequiredService<FrontOptions>().Enabled && endpoints.Faults.Keys.Any(key => key < 0))
            {
                throw new ComponentChangeException("The proxy could not be started");
            }

            return;
        }

        if (role == "subscriptions")
        {
            var saved = await services.GetRequiredService<SubscriptionStore>().ReadAsync(ct).ConfigureAwait(false);
            Check(await subscriptions.ApplyAsync(saved, ct).ConfigureAwait(false));
        }
        else if (savedUpdates is not null)
        {
            Check(await releases.ApplyAsync(savedUpdates, ct).ConfigureAwait(false));
        }

        await endpoints.SettleAsync(ct).ConfigureAwait(false);
    }

    private static void Check(string error)
    {
        if (error.Length > 0)
        {
            throw new ComponentChangeException(error);
        }
    }
}
