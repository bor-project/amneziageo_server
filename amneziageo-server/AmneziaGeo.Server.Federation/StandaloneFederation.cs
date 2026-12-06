using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Updates;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record StandaloneFederationOptions(string Role, bool IsEnabled, string Database)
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
        var options = OpenStandaloneExchange(directory, role, settings.IsEnabled);
        builder.AddStandaloneExchange(options);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(publications);
        builder.Services.AddSingleton<StandaloneFederationGrants>();
        builder.Services.AddSingleton<StandaloneFederationSource>();
        builder.Services.AddSingleton<IFederationAvailability>(services => services.GetRequiredService<StandaloneFederationSource>());
        builder.Services.AddSingleton<IFederationCatalogSource>(services => services.GetRequiredService<StandaloneFederationSource>());
        builder.Services.AddSingleton<IFederationReplicaSource>(services => services.GetRequiredService<StandaloneFederationSource>());
        builder.AddFederationReplicas(Path.GetDirectoryName(options.Database)!);
        builder.Services.AddScoped<FederationRecovery>();
    }

    internal static async Task AddStandaloneUpdateFederationAsync(this WebApplicationBuilder builder, ReleaseStore releases,
        CancellationToken ct)
    {
        var directory = builder.Configuration["Federation:StateDirectory"];
        var options = OpenStandaloneExchange(string.IsNullOrWhiteSpace(directory) ? releases.Directory : directory, "updates", enabled: true);
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(options.ConnectionString).Options);
        await using (db.ConfigureAwait(false))
        {
            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        }

        builder.AddStandaloneExchange(options);
        builder.Services.AddSingleton(releases);
        builder.Services.AddSingleton<StandaloneUpdateCatalog>();
        builder.Services.AddSingleton<IFederationAvailability>(services => services.GetRequiredService<StandaloneUpdateCatalog>());
        builder.Services.AddSingleton<IFederationCatalogSource>(services => services.GetRequiredService<StandaloneUpdateCatalog>());
    }

    private static StandaloneFederationOptions OpenStandaloneExchange(string directory, string role, bool enabled)
    {
        var state = Path.Combine(Path.GetFullPath(directory), "federation");
        var database = Path.Combine(state, "exchange.db");
        PrepareFiles(state, database);
        return new StandaloneFederationOptions(role, enabled, database);
    }

    private static void AddStandaloneExchange(this WebApplicationBuilder builder, StandaloneFederationOptions options)
    {
        builder.Services.AddSingleton(options);
        builder.Services.AddDbContext<AppDbContext>(db => db.UseSqlite(options.ConnectionString));
        builder.Services.AddScoped<FederationStore>();
        builder.Services.AddScoped<FederationPairing>();
        builder.Services.AddScoped<FederationSync>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<FederationTransport>();
        builder.Services.AddSingleton<FederationOperations>();
        builder.Services.AddSingleton<FederationSignatures>();
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
        if (options.IsEnabled)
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
            if (scope.ServiceProvider.GetService<StandaloneFederationGrants>() is { } grants)
            {
                await grants.PrepareAsync(ct).ConfigureAwait(false);
                var options = scope.ServiceProvider.GetRequiredService<StandaloneFederationOptions>();
                await scope.ServiceProvider.GetRequiredService<FederationStore>()
                    .PreserveStandaloneTrustAsync(options.Role, ct).ConfigureAwait(false);
            }
        }
    }

    internal static void MapStandaloneFederation(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<StandaloneFederationOptions>();
        var settings = app.Services.GetRequiredService<SubscriptionSettings>();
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
        app.MapFederationRecovery(_ => options.Role);
        app.MapGet($"/api/federation/public/{options.Role}/{{token}}", (HttpContext http, string token, FederationStore store,
            FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
            FederationReplicaDelivery.WritePublicAsync(http, token, store, protection, settings, time, options.Role, ct));
        if (options.Role == "configs")
        {
            app.MapGet("/api/federation/public/configs/{token}/{memberId:long}", (HttpContext http, string token, long memberId,
                FederationStore store, FederationReplicaProtection protection, TimeProvider time, CancellationToken ct) =>
                FederationReplicaDelivery.WritePublicAsync(http, token, store, protection, settings, time, options.Role, ct, memberId));
        }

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
