using AmneziaGeo.Server.Api.Clients;
using AmneziaGeo.Server.Api.ClientUpdates;
using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Api.Xray;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AmneziaGeo.Server.Tests;

internal static class PersonalXrayFixture
{
    internal static void AddServices(IServiceCollection services)
    {
        var protection = new EphemeralDataProtectionProvider();
        services.TryAddSingleton<IDataProtectionProvider>(protection);
        var health = new PanelHealth(string.Empty, "test.db");
        services.TryAddSingleton(health);
        services.TryAddSingleton<ClientUpdateState>();
        services.TryAddSingleton<LocalComponents>();
        var process = new Core();
        services.TryAddSingleton<IXrayCoreProcess>(process);
        services.AddSingleton<XrayInterfaceGate>();
        services.AddSingleton<XrayRouteSignal>();
        services.AddSingleton<NativeXrayStore>();
        services.AddSingleton<NativeXrayRuntime>();
        services.AddSingleton<NativeXrayInbounds>();
        services.AddSingleton<NativeXrayClients>();
        services.AddSingleton<IXrayInterfaceReader>(provider => provider.GetRequiredService<NativeXrayInbounds>());
        services.AddSingleton<IXrayInterfaceWriter>(provider => provider.GetRequiredService<NativeXrayInbounds>());
        services.AddSingleton<IXrayInventory>(provider => provider.GetRequiredService<NativeXrayInbounds>());
        services.AddSingleton<IXrayClients>(provider => provider.GetRequiredService<NativeXrayClients>());
        services.AddSingleton<IXrayClientPolicyWriter>(provider => provider.GetRequiredService<NativeXrayClients>());
        services.AddSingleton<IXraySubscriptionPolicy>(provider => provider.GetRequiredService<NativeXrayClients>());
        services.AddScoped<XrayInterfaceService>();
        services.AddScoped<XrayConfigurationService>();
        services.AddScoped<PersonalXrayProvisioner>();
    }

    internal static async Task<Guid> AddInboundAsync(
        Bench bench,
        int port,
        CancellationToken ct,
        string protocol = "vless")
    {
        var interfaces = bench.Services.GetRequiredService<XrayInterfaceService>();
        var view = await interfaces.ListAsync(true, ct).ConfigureAwait(false);
        var name = $"inbound-{port}";
        var fields = new XrayInterfaceFields(name, "127.0.0.1", port, "", "/x", "auto", "example.org:443",
            ["example.org"], ["0123"], null, "server.example.org", port, Protocol: protocol);
        var id = Guid.NewGuid();
        var create = new XrayInterfaceRequest(id, "create", view.PanelId!, null, fields, null, null, null);
        await ApplyAsync(create).ConfigureAwait(false);
        var inventory = await interfaces.ListAsync(true, ct).ConfigureAwait(false);
        var item = inventory.Items.Single(one => one.Id == id);
        var enable = new XrayInterfaceRequest(id, "switch", item.PanelId, item.InboundId, null, true, item.Revision, null);
        await ApplyAsync(enable).ConfigureAwait(false);
        return id;

        async Task ApplyAsync(XrayInterfaceRequest request)
        {
            var preview = await interfaces.PreviewAsync(request, ct).ConfigureAwait(false);
            var change = request with { Revision = preview.Revision };
            var saved = await interfaces.ApplyAsync(change, ct).ConfigureAwait(false);
            Assert.Equal("recorded", saved.State);
        }
    }

    private sealed class Core : IXrayCoreProcess
    {
        public string State => Running ? "running" : "stopped";
        public bool Running { get; private set; }
        public int Port => 26711;
        public Task<string> VersionAsync(CancellationToken ct) => Task.FromResult("fixture");
        public Task ValidateAsync(string config, CancellationToken ct) => Task.CompletedTask;
        private string? _document;

        public Task<XrayRouteResult> TestAsync(XrayRouteQuestion question, CancellationToken ct)
        {
            var domain = "full:" + question.Host;
            var matched = _document?.Contains(domain, StringComparison.Ordinal) == true;
            var result = new XrayRouteResult(matched, XrayRouteBuilder.Probe, []);
            return Task.FromResult(result);
        }

        public Task<NativeXrayUsage> UsageAsync(bool withAddresses, CancellationToken ct) =>
            Task.FromResult(NativeXrayUsage.Empty);

        public Task RestartAsync(string? config, CancellationToken ct)
        {
            _document = config;
            Running = config is not null;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Running = false;
            return ValueTask.CompletedTask;
        }
    }
}
