using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Federation;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Dns;
using AmneziaGeo.Server.Routing.Traffic;
using AmneziaGeo.Server.Subscriptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Server.Tests;

public sealed partial class PersonalAccessTests
{
    private const string PanelPath = "/api/personal";
    private const string PreviewPath = PanelPath + "/preview";
    private const string ApplyPath = PanelPath + "/apply";

    private static WebApplication PanelApplication(
        Bench bench,
        CertificateVerdicts? verdicts = null,
        Action<WebApplicationBuilder>? delegation = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var services = builder.Services;
        services.AddServerDatabase(bench.DatabasePath, bench.Options);
        FeedServices(services);
        Share<TimeProvider>();
        Share<ITokenIssuer>();
        Share<IDataProtectionProvider>();
        Share<Ledger>();
        Share<Kernel>();
        Share<TrafficLedger>();
        Share<SubscriptionState>();
        Share<SubscriptionChanges>();
        services.AddSingleton<DnsState>();
        services.AddSingleton<DnsHolders>();
        services.AddSingleton<WebOptions>();
        services.AddScoped<SubscriptionFeed>();
        if (verdicts is not null)
        {
            services.AddSingleton(verdicts);
            services.AddSingleton<SubscriptionCertificates>();
        }

        delegation?.Invoke(builder);
        var app = builder.Build();
        app.UseBearer();
        app.MapPersonalPanel();
        if (delegation is not null)
        {
            app.MapPersonalDelegation();
        }
        return app;

        void Share<T>() where T : class
        {
            var service = bench.Services.GetRequiredService<T>();
            services.AddSingleton(service);
        }
    }

    private static HttpClient PanelClient(
        Bench bench,
        WebApplication app,
        params string[] scopes)
    {
        var url = app.Urls.Single();
        var address = new Uri(url);
        var client = new HttpClient { BaseAddress = address };
        if (scopes.Length > 0)
        {
            var permissions = scopes.ToHashSet(StringComparer.Ordinal);
            var caller = new Principal(1, "operator", AuthScheme.Password, 1, permissions);
            var token = bench.Issuer.Issue(caller, bench.Clock.Now);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static async Task<PersonalPanelState> StateAsync(
        HttpClient api,
        CancellationToken ct,
        params string[] secrets)
    {
        using var response = await api.GetAsync(PanelPath, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var forbidden = new[] { "tokenHash", "protectedToken", "hardwareHash", "installationHash", "bindingId", "#ag2." };
        var exposed = forbidden.Concat(secrets).Any(value => json.Contains(value, StringComparison.OrdinalIgnoreCase));
        Assert.False(exposed);
        var state = JsonSerializer.Deserialize<PersonalPanelState>(json, JsonSerializerOptions.Web);
        Assert.NotNull(state);
        return state;
    }

    private static async Task<PanelPreview> PreviewAsync(
        HttpClient api,
        PanelDraft draft,
        CancellationToken ct)
    {
        using var response = await api.PostAsJsonAsync(PreviewPath, draft, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await response.Content.ReadFromJsonAsync<PanelPreview>(ct).ConfigureAwait(false);
        Assert.NotNull(preview);
        Assert.NotEmpty(preview.Confirmation);
        return preview;
    }

    private static async Task ApplyAsync(
        HttpClient api,
        PanelDraft draft,
        PanelPreview preview,
        CancellationToken ct)
    {
        var approved = draft with { Confirmation = preview.Confirmation };
        using var saved = await api.PostAsJsonAsync(ApplyPath, approved, ct).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
    }

    private static async Task RefusedAsync(
        HttpClient api,
        string path,
        PanelDraft draft,
        HttpStatusCode status,
        string code,
        CancellationToken ct)
    {
        using var response = await api.PostAsJsonAsync(path, draft, ct).ConfigureAwait(false);
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Failure>(ct).ConfigureAwait(false);
        Assert.NotNull(error);
        Assert.Equal(code, error.Error);
    }
}
