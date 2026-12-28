using AmneziaGeo.Server.Api.Components;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace AmneziaGeo.Server.Tests;

public sealed class SubscriptionNameTests
{
    private static readonly Guid OwnerId = new("be0f93fa-7461-4f66-87c7-ac6b60169b24");

    [Theory]
    [InlineData("", "sub.example", "sub.example-Анна")]
    [InlineData("{HOST}-{CLIENT}", "", "Анна")]
    [InlineData("{HOST}", "", "Анна")]
    [InlineData("{ client } | {Id}", "sub.example", "Анна | be0f93fa-7461-4f66-87c7-ac6b60169b24")]
    public void NamesSubscriptionsByHostClientAndPublicOwnerId(string template, string host, string expected)
    {
        var title = SubscriptionName.Fill(template, host, "Анна", OwnerId);
        Assert.Equal(expected, title);
    }

    [Fact]
    public void TruncationPreservesWholeSurrogatePairs()
    {
        var length = SubscriptionRules.MaxTitleLength - 1;
        var prefix = new string('A', length);
        var name = prefix + "🌐";
        var title = SubscriptionName.Fill("{CLIENT}", "sub.example", name, OwnerId);
        Assert.Equal(prefix, title);
    }

    [Theory]
    [InlineData("{TOKEN}")]
    [InlineData("{INTERFACE}")]
    [InlineData("{}")]
    [InlineData("office\n{HOST}")]
    public void RejectsUnknownKeysAndControlCharacters(string template)
    {
        var settings = PanelDefaults.Settings with { SubscriptionNameTemplate = template };
        var fault = PanelRules.Check(settings);
        Assert.Equal("bad-subscription-name-template", fault?.Code);
    }

    [Fact]
    public void RejectsLongTemplates()
    {
        var length = SubscriptionName.MaxLength + 1;
        var settings = PanelDefaults.Settings with { SubscriptionNameTemplate = new string('a', length) };
        var fault = PanelRules.Check(settings);
        Assert.Equal("long-subscription-name-template", fault?.Code);
    }

    [Fact]
    public void MissingValuesPreserveTheSavedTemplateAndBlankResetsIt()
    {
        var held = PanelDefaults.Settings with { SubscriptionNameTemplate = "{ID}" };
        var request = new PanelRequest(null, null, 8443, false, null, null, null, "en", false);
        var previous = PanelAnswers.Draft(request, held);
        var reset = request with { SubscriptionNameTemplate = " " };
        var defaults = PanelAnswers.Draft(reset, held);
        var chosen = request with { SubscriptionNameTemplate = " {CLIENT} " };
        var draft = PanelAnswers.Draft(chosen, held);
        var options = new WebOptions();
        var place = new PanelPlace(8443, "/", false);
        var response = PanelAnswers.Panel(draft, held, options, false, place);
        Assert.Equal("{ID}", previous.SubscriptionNameTemplate);
        Assert.Equal("{HOST}-{CLIENT}", defaults.SubscriptionNameTemplate);
        Assert.Equal("{CLIENT}", response.SubscriptionNameTemplate);
        Assert.False(response.Pending);
    }

    [Theory]
    [InlineData(true, "{CLIENT}")]
    [InlineData(false, "{ID}")]
    public void OnlyTheInstalledComponentAcceptsChangesAndPreviews(bool active, string expected)
    {
        var roles = new LocalRoles(false, false, active, false);
        var held = PanelDefaults.Settings with { SubscriptionNameTemplate = "{ID}" };
        var request = new PanelRequest(null, null, 8443, false, null, null, null, "en", false, SubscriptionNameTemplate: "{CLIENT}");
        var draft = PanelAnswers.Draft(request, held, roles);
        var allowed = roles.Allows("/api/panel/subscription-names");
        Assert.Equal(active, allowed);
        Assert.Equal(expected, draft.SubscriptionNameTemplate);
    }

    [Fact]
    public async Task PersistsTemplateIndependentlyAndPreviewsPublicSampleValues()
    {
        var ct = TestContext.Current.CancellationToken;
        using var bench = new Bench();
        var settings = PanelDefaults.Settings with { SubscriptionNameTemplate = "{CLIENT}-{HOST}" };
        var saved = await bench.Panel.SaveAsync(settings, ct).ConfigureAwait(false);
        Assert.True(saved.IsOk, saved.Message);
        var subscriptions = new SubscriptionStore(bench.Db);
        var legacy = SubscriptionDefaults.Settings with { Domains = ["sub.example"], Title = "Legacy" };
        await subscriptions.SaveAsync(legacy, ct).ConfigureAwait(false);
        using var scope = bench.Scopes.CreateScope();
        var panels = scope.ServiceProvider.GetRequiredService<PanelStore>();
        var fresh = scope.ServiceProvider.GetRequiredService<SubscriptionStore>();
        var read = await panels.ReadAsync(ct).ConfigureAwait(false);
        var unchanged = await fresh.ReadAsync(ct).ConfigureAwait(false);
        Assert.Equal("{CLIENT}-{HOST}", read.SubscriptionNameTemplate);
        Assert.Equal("Legacy", unchanged.Title);

        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("panel.example");
        var answer = await PanelEndpoints.SubscriptionNamesAsync(context, fresh, panels, ct).ConfigureAwait(false);
        var sample = Assert.IsType<Ok<NameSample>>(answer).Value;
        Assert.NotNull(sample);
        Assert.Equal(3, sample.Values.Count);
        Assert.Equal("sub.example", sample.Values["HOST"]);
        Assert.Equal("client", sample.Values["CLIENT"]);
        Assert.Equal("aaaaaaaa-0000-4000-8000-000000000001", sample.Values["ID"]);
    }
}
