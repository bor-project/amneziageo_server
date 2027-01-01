using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Backup;
using AmneziaGeo.Server.Api.Balancers;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Diagnostics;
using AmneziaGeo.Server.Api.Exchange;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Firewall;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Geo;
using AmneziaGeo.Server.Api.Names;
using AmneziaGeo.Server.Api.Outbounds;
using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Api.Services;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Updates;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using AmneziaGeo.Server.Dal;

if (args is [HandoverCommand.Name, ..])
{
    return await HandoverCommand.RunAsync(CancellationToken.None).ConfigureAwait(false);
}

var builder = WebApplication.CreateBuilder(args);

await builder.RestoreDatabaseAsync(CancellationToken.None).ConfigureAwait(false);
builder.Services.AddSystemd();
builder.AddJournal();
builder.AddListening();
builder.Services.AddControllers();
builder.Services.AddServerAuth(builder.Configuration);
builder.Services.AddOverview();
builder.Services.AddSingleton<IBootTool, BootTool>();
builder.Services.AddSingleton<BootHealth>();
builder.Services.AddGeo(builder.Configuration);
builder.Services.AddOutbounds(builder.Configuration);
builder.Services.AddEndpoints();
builder.Services.AddClients(builder.Configuration);
builder.Services.AddResolver();
builder.Services.AddAccessLog(builder.Configuration);
builder.Services.AddNames(builder.Configuration);
builder.Services.AddPanel();
builder.Services.AddEndpointServices(builder.Configuration);
builder.Services.AddFirewall();
builder.Services.AddTunnelGate();
builder.Services.AddSubscriptions();
builder.Services.AddClientUpdates();
builder.Services.AddSingleton<LocalComponents>();
builder.Services.AddSingleton<ComponentRuntime>();
builder.Services.AddSingleton<IFederationTransport, FederationTransport>();
builder.Services.AddSingleton<IFederationAvailability, FederationAvailability>();
builder.Services.AddScoped<FederationPairing>();
builder.Services.AddScoped<FederationUdpTargets>();
builder.Services.AddScoped<IFederationUdpTargets>(services => services.GetRequiredService<FederationUdpTargets>());
builder.Services.AddSingleton<PackageUdpTargets>();
builder.Services.AddSingleton<FederationUdpTargetRuntime>();
builder.Services.AddSingleton<IFederationUdpTargetAccessChanges>(services => services.GetRequiredService<FederationUdpTargetRuntime>());
builder.Services.AddHostedService<PackageUdpTargetWorker>();
builder.Services.AddSingleton<FederationOperations>();
builder.Services.AddSingleton<FederationSignatures>();
builder.Services.AddScoped<IFederationCatalogSource, FederationCatalogs>();
builder.Services.AddScoped<FederationSync>();
builder.Services.AddScoped<LinkedProxyCredentials>();
var proxyState = Environment.GetEnvironmentVariable("PROXY_STATE") ?? "/var/lib/amneziageo-proxy";
PackageLinkedQuicWorker.Add(builder.Services, proxyState, PackageLinkedQuicState.Panel);
builder.Services.AddScoped<IFederationQuicSource, FederationQuicSource>();
builder.Services.AddScoped<FederationProxyOffers>();
builder.Services.AddScoped<LinkedProxyOffers>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<FederationLinkCheck>();
builder.AddFederationReplicas();
builder.AddXray();
builder.Services.AddPersonalAccess();
builder.Services.AddPersonalFeed();
builder.Services.AddPersonalDelegation();
builder.Services.AddScoped<PersonalTrafficMeters>();
builder.Services.AddHostedService<PersonalTrafficWorker>();
builder.Services.AddHostedService<TrafficExchangeWorker>();
builder.Services.AddScoped<FederationRecovery>();
builder.Services.AddFederationChanges();
builder.Services.AddHostedService<FederationWorker>();
builder.Services.AddHostedService<FederationCheckWorker>();
builder.Services.AddServiceWatch();
builder.Services.AddUpdates(builder.Configuration);
builder.Services.AddApiDescription();

var app = builder.Build();

if (!app.TryMigrateDatabase())
{
    await app.DisposeAsync().ConfigureAwait(false);
    return 1;
}

app.ReportListening();
app.WriteHealth();
await app.Services.GetRequiredService<CertificateCatalogRefresh>().RefreshAsync(CancellationToken.None, settle: false).ConfigureAwait(false);
await app.Services.GetRequiredService<ClientMeter>().InitializeAsync(CancellationToken.None).ConfigureAwait(false);
app.SeedPanel();
await app.Services.GetRequiredService<LocalComponents>().LoadAsync(CancellationToken.None).ConfigureAwait(false);
app.SettleFirewall();
app.StartOverview();

app.UseForwarded();
app.UseEndpointServices();
app.UseAnswerSlots();
app.UseTunnelGate();
app.UseSubscriptions();
app.UseClientUpdates();
app.UsePanel();
app.UseStaticFiles();
app.UseBearer();
app.UseInstalledComponents();

app.MapGet(PanelServices.HealthPath, () => new
{
    status = "ok",
    version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0",
    time = DateTimeOffset.UtcNow
});

app.MapOverview();
app.MapAwg();
app.MapAuth();
app.MapUsers();
app.MapRoles();
app.MapTokens();
app.MapConfigs();
app.MapClients();
app.MapPersonalPanel();
app.MapTemplates();
app.MapPresets();
app.MapGeo();
GeoDelivery.Map(app);
app.MapGeoEntries();
app.MapOutbounds();
app.MapFederation();
app.MapPersonalDelegation();
app.MapFederationReplicas();
app.MapFederationReplicaAdmin();
app.MapFederationRecoveryAdmin();
app.MapFederationReplicaFeeds();
app.MapFederationRecovery(http => http.RequestServices.GetRequiredService<SubscriptionState>().Current.IsEnabled ? null : "amnezia");
app.MapTransportProxies();
app.MapBalancers();
app.MapRules();
app.MapRoutingExchange();
app.MapResolver();
app.MapPanel();
HelloEndpoint.Map(app);
app.MapXray();
app.MapTerms();
app.MapSubscriptions();
app.MapClientUpdates();
app.MapComponents();
app.MapDiagnostics();
app.MapBoot();
app.MapAccess();
app.MapUpdates();
app.MapBackup();
app.MapFirewall();
app.MapApiDescription();
app.MapControllers();
app.MapPanelPage();

try
{
    await app.StartAsync().ConfigureAwait(false);
}
catch (IOException ex) when (StartFailure.IsPortTaken(ex))
{
    return await StartFailure.LeaveAsync(app, app.Logger, ex).ConfigureAwait(false);
}

await app.WaitForShutdownAsync().ConfigureAwait(false);
await app.DisposeAsync().ConfigureAwait(false);

return 0;
