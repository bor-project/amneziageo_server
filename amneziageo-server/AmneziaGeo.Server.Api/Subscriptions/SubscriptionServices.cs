using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Core.PersonalSubscriptions;
using AmneziaGeo.Server.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Core.Panel;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AmneziaGeo.Server.Api.Subscriptions;

/// <summary>
/// Wires the subscriptions into the container and the pipeline.
/// </summary>
public static class SubscriptionServices
{
    internal static void AddPersonalFeed(this IServiceCollection services)
    {
        services.AddKeyedScoped<IPersonalFileSource, PersonalAwgFileSource>(AccessProtocol.Awg);
        services.AddKeyedScoped<IPersonalFileSource, PersonalXrayFileSource>(AccessProtocol.Xray);
        services.TryAddScoped<RoutingCatalogSource>();
        services.AddScoped<PersonalPublication>();
        services.AddScoped<PersonalSubscriptionLinks>();
        services.AddScoped<PersonalHappInvitations>();
        services.AddScoped<IPersonalHappSource, PersonalHappFeed>();
        services.AddScoped<PersonalSubscriptionFeed>();
        services.AddScoped<IPersonalSubscriptionSource>(provider => provider.GetRequiredService<PersonalSubscriptionFeed>());
    }

    /// <summary>
    /// Registers the server, the feed, the page and the holds of the subscriptions.
    /// </summary>
    public static IServiceCollection AddSubscriptions(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<SubscriptionState>();
        services.AddSingleton<SubscriptionChanges>();
        services.AddSingleton<CertificateVerdicts>();
        services.AddSingleton<SubscriptionCertificates>();
        services.AddSingleton<DeviceHolds>();
        services.AddSingleton<SubscriptionServer>();
        services.AddHostedService(provider => provider.GetRequiredService<SubscriptionServer>());
        services.AddScoped<SubscriptionFeed>();
        services.TryAddScoped<RoutingCatalogSource>();
        services.AddScoped<MixedRoutingSource>();
        services.AddScoped<IHappRoutingSource, HappRoutingSource>();
        services.AddScoped<HelloSubscriptions>();
        services.AddScoped<SubscriptionViewReader>();
        services.AddScoped<IFederationReplicaSource, FederationReplicaFeeds>();
        services.AddScoped<ISubscriptionSource>(provider => provider.GetRequiredService<SubscriptionFeed>());
        services.AddScoped<ISubscriptionSetSource>(provider => provider.GetRequiredService<SubscriptionFeed>());
        services.AddSingleton(provider => SubscriptionPage.Of(provider.GetRequiredService<IWebHostEnvironment>()));

        return services;
    }

    /// <summary>
    /// Answers the subscriptions that share the port of the panel.
    /// </summary>
    public static WebApplication UseSubscriptions(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var state = app.Services.GetRequiredService<SubscriptionState>();
        var panel = app.Services.GetRequiredService<PanelSettings>();
        var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
        var certificates = app.Services.GetRequiredService<SubscriptionCertificates>();
        app.Use(async (context, next) =>
        {
            var settings = state.Current;
            var path = context.Request.Path;
            var resource = SubscriptionAnswer.IsPersonal(path, settings) || SubscriptionAnswer.IsGeo(path, settings);
            if (settings.IsEnabled
                && (settings.Separate && settings.Port == panel.Port
                    || !settings.Separate && (resource || SubscriptionAnswer.UsesPanelFormat(context, settings)))
                && (resource || (SubscriptionAnswer.Asked(path, settings)
                    ?? SubscriptionAnswer.AskedHold(path, settings)
                    ?? SubscriptionAnswer.AskedConfig(path, settings)?.Subscription) is not null))
            {
                if (certificates.OnRequest(context).IsGood)
                {
                    await SubscriptionAnswer.WriteAsync(context, settings, scopes).ConfigureAwait(false);
                }
                else
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                }

                return;
            }

            await next(context).ConfigureAwait(false);
        });

        return app;
    }
}
