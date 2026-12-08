using System.Runtime.InteropServices;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Core.Diagnostics;
using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Api.Diagnostics;

/// <summary>
/// The versions of what the panel runs on.
/// </summary>
public sealed record DiagnosticsResponse(string Runtime, string Distribution, string Kernel, string Wstunnel)
{
    public IReadOnlyList<TunnelAddressConflict> AddressConflicts { get; init; } = [];
}

/// <summary>
/// The routes the panel reports on itself through.
/// </summary>
public static class DiagnosticsEndpoints
{
    /// <summary>
    /// Maps the routes of the diagnostics.
    /// </summary>
    public static IEndpointRouteBuilder MapDiagnostics(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        var reading = routes.MapGroup("/api/diagnostics").RequireScope(Scopes.ManageAccess);
        reading.MapGet("/", ReadAsync);
        reading.MapGet("/log", Log);

        return routes;
    }

    private static IResult Log(Guid? reference, PanelJournal journal, JournalRecords records, ILoggerFactory loggerFactory)
    {
        if (reference is not { } id)
        {
            return Results.Ok(journal.Latest());
        }

        try
        {
            var entry = journal.Find(id) ?? records.Find(id);

            return Results.Ok(entry is null ? Array.Empty<JournalEntry>() : new[] { entry });
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            loggerFactory.CreateLogger(nameof(DiagnosticsEndpoints)).LogDebug(ex, "The journal reference was not read");

            return Results.Ok(Array.Empty<JournalEntry>());
        }
    }

    private static async Task<IResult> ReadAsync(AppDbContext db, CancellationToken ct)
    {
        var wstunnel = await HostVersions.WstunnelAsync(ct).ConfigureAwait(false);

        return Results.Ok(new DiagnosticsResponse(
            RuntimeInformation.FrameworkDescription,
            HostVersions.Distribution(),
            HostVersions.Kernel(),
            wstunnel)
        {
            AddressConflicts = await TunnelAddressConflicts.ListAsync(db, ct).ConfigureAwait(false),
        });
    }
}
