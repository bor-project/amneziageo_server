using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Api.Updates;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Dal;

namespace AmneziaGeo.Server.Api.Components;

/// <summary>
/// Reports components hosted by the panel.
/// </summary>
public sealed class LocalComponents(
    IServiceScopeFactory scopes, PanelHealth health, ClientUpdateState updates, ILogger<LocalComponents> logger)
{
    internal const string FileName = "local-components";

    private readonly string _file = Path.Combine(DataDirectory(health), FileName);
    private volatile ComponentCatalog _catalog = ComponentCatalog.Empty;
    private ComponentCatalog? _published;
    private bool _installed;

    internal ComponentCatalog Catalog => _catalog;

    internal async Task LoadAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        _installed = await scope.ServiceProvider.GetRequiredService<PanelStore>()
            .HasLocalComponentsAsync(ct).ConfigureAwait(false);
        if (_installed)
        {
            Watch(ServicesReport.None);
            return;
        }

        try
        {
            File.Delete(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Local component status could not be removed from {File}", _file);
        }
    }

    internal void Watch(ServicesReport report)
    {
        if (!_installed)
        {
            return;
        }

        var subscription = Status(report, ServiceChecks.Subscription);
        var update = updates.Current.Own ? Status(report, ServiceChecks.Updates) : Embedded("stopped");
        var catalog = new ComponentCatalog(update, subscription, subscription);
        _catalog = catalog;
        if (_published == catalog)
        {
            return;
        }

        var next = _file + "." + Path.GetRandomFileName();
        try
        {
            using (var writer = new StreamWriter(new FileStream(next, FileMode.CreateNew)))
            {
                writer.WriteLine("updates " + catalog.Updates.State);
                writer.WriteLine("subscriptions " + catalog.Subscriptions.State);
                writer.WriteLine("configs " + catalog.Configs.State);
            }

            File.Move(next, _file, overwrite: true);
            _published = catalog;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Local component status could not be written to {File}", _file);
        }
        finally
        {
            try
            {
                File.Delete(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Local component status staging file could not be removed from {File}", next);
            }
        }
    }

    internal static ComponentStatus Embedded(string state) => new(true, "local", state, false);

    private static ComponentStatus Status(ServicesReport report, string kind)
    {
        if (report.Checked is null)
        {
            return Embedded("unknown");
        }

        var service = report.Services.FirstOrDefault(one => one.Kind == kind);
        return Embedded(service switch
        {
            null => "stopped",
            { Works: true } => "running",
            _ => "unknown",
        });
    }

    private static string DataDirectory(PanelHealth health)
    {
        if (Environment.GetEnvironmentVariable("AMNEZIAGEO_DATA") is { Length: > 0 } directory)
        {
            return directory;
        }

        var mode = UpdateModes.Detect(AppContext.BaseDirectory, File.Exists,
            Environment.GetEnvironmentVariable(UpdateModes.ContainerVariable));

        return mode == UpdateModes.Manual ? Path.GetDirectoryName(health.File) ?? "." : "/var/lib/amneziageo-server";
    }
}
