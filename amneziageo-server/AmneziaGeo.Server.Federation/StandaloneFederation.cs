using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record StandaloneFederationOptions(string Role, SubscriptionSettings Listener, string Database)
{
    internal string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = Database,
        ForeignKeys = true,
        Mode = SqliteOpenMode.ReadWrite,
    }.ToString();
}

internal static class StandaloneFederation
{
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    internal static void AddStandaloneFederation(this WebApplicationBuilder builder, string directory,
        string role, SubscriptionSettings settings, SubscriptionPublications publications)
    {
        var state = Path.Combine(Path.GetFullPath(directory), "federation");
        var database = Path.Combine(state, "exchange.db");
        PrepareFiles(state, database);
        var options = new StandaloneFederationOptions(role, settings, database);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(publications);
        builder.Services.AddDbContext<AppDbContext>(db => db.UseSqlite(options.ConnectionString));
        builder.Services.AddScoped<FederationStore>();
        builder.Services.AddScoped<FederationPairing>();
        builder.Services.AddScoped<FederationSync>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<FederationTransport>();
        builder.Services.AddSingleton<FederationOperations>();
        builder.Services.AddSingleton<FederationSignatures>();
        builder.Services.AddSingleton<StandaloneFederationGrants>();
        builder.Services.AddSingleton<StandaloneFederationSource>();
        builder.Services.AddSingleton<IFederationAvailability>(services => services.GetRequiredService<StandaloneFederationSource>());
        builder.Services.AddSingleton<IFederationCatalogSource>(services => services.GetRequiredService<StandaloneFederationSource>());
        builder.Services.AddSingleton<IFederationReplicaSource>(services => services.GetRequiredService<StandaloneFederationSource>());
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
        builder.AddFederationReplicas(state);
        if (settings.IsEnabled)
        {
            builder.Services.AddHostedService<FederationWorker>();
        }
    }

    internal static async Task PrepareStandaloneFederationAsync(this WebApplication app, CancellationToken ct)
    {
        var scope = app.Services.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync(ct).ConfigureAwait(false);
            await scope.ServiceProvider.GetRequiredService<StandaloneFederationGrants>().PrepareAsync(ct).ConfigureAwait(false);
        }
    }

    internal static void MapStandaloneFederation(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<StandaloneFederationOptions>();
        var settings = options.Listener;
        if (!settings.IsEnabled)
        {
            return;
        }

        app.Use(async (http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api/federation"))
            {
                http.Response.Headers.CacheControl = "no-store";
                http.Response.Headers["Referrer-Policy"] = "no-referrer";
                if (settings.Domains.Count > 0
                    && !settings.Domains.Contains(http.Request.Host.Host, StringComparer.OrdinalIgnoreCase))
                {
                    http.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            await next(http).ConfigureAwait(false);
        });
        app.MapFederationExchange(requireSigning: true);
        app.MapFederationReplicas();
        if (options.Role == "subscriptions")
        {
            app.MapGet("/api/federation/subscriptions/{token}", (HttpContext http, string token, FederationStore store,
                FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
                FederationReplicaDelivery.WriteSubscriptionAsync(http, token, store, protection, settings, time, ct));
        }

        app.MapGet("/api/federation/configs/{token}", (HttpContext http, string token, FederationStore store,
            FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
            FederationReplicaDelivery.WriteConfigAsync(http, token, null, store, protection, settings, time, ct, options.Role));
        app.MapGet("/api/federation/configs/{token}/{memberId:long}", (HttpContext http, string token, long memberId,
            FederationStore store, FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
            FederationReplicaDelivery.WriteConfigAsync(http, token, memberId, store, protection, settings, time, ct, options.Role));
    }

    private static void PrepareFiles(string state, string database)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(state);
        }
        else
        {
            Directory.CreateDirectory(state, PrivateDirectory);
            if ((File.GetUnixFileMode(state) & ~PrivateDirectory) != 0
                || File.Exists(database) && (File.GetUnixFileMode(database) & ~PrivateFile) != 0)
            {
                throw new InvalidDataException("The federation state directory and database must be private.");
            }
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = PrivateFile;
        }

        using var file = new FileStream(database, options);
    }
}
