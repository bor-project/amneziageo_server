using System.Text.Json.Serialization;
using AmneziaGeo.Server.Api.Subscriptions;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Core.Tls;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Services;

internal sealed record HelloSubscriptionProbe(
    string? Format,
    string? Revision = null,
    Guid? Subscription = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Routing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Protocol = null)
{
    internal const string Mixed = "mixed-v1";
    internal const string Personal = "personal-v2";

    internal bool IsMixed => Format == Mixed && Subscription is null && Protocol is null && ValidRevision;
    internal bool IsPersonal => Format == Personal && Subscription is { } id && id != Guid.Empty && ValidRevision
        && Protocol is null or "awg" or "xray";
    internal bool IsRouted => Routing == SubscriptionAnswer.MixedRoutingVersion;

    private bool ValidRevision => Revision is null
        || Revision.Length == 32 && Revision.All(char.IsAsciiHexDigitLower);
}

internal sealed record HelloSubscriptionVersion(
    string Format,
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Revision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Url,
    string[] Managed)
{
    internal const string Feature = "subscriptionSync";
}

internal sealed class HelloSubscriptions
{
    private readonly SubscriptionState _state;
    private readonly PanelSettings _panel;
    private readonly IServiceProvider _services;

    /// <summary>
    /// ctor
    /// </summary>
    public HelloSubscriptions(
        SubscriptionState state,
        PanelSettings panel,
        IServiceProvider services)
    {
        _state = state;
        _panel = panel;
        _services = services;
    }

    internal async Task<HelloSubscriptionVersion?> MixedAsync(
        HttpContext context,
        HelloSubscriptionProbe probe,
        string subscription,
        string member,
        bool restricted,
        CancellationToken ct)
    {
        var settings = _state.Current;
        var request = context.Request;
        var selection = _services.GetService<CertificateSelection>();
        var url = SubscriptionAnswer.XrayAddress(
            settings, _panel, request.IsHttps, request.Host.Host, subscription, selection, mixed: true);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        if (probe.IsRouted)
        {
            url += "&routing=" + SubscriptionAnswer.MixedRoutingVersion;
        }

        var check = Check(HelloSubscriptionProbe.Mixed, url);
        if (restricted || _services.GetService<ISubscriptionSetSource>() is not { } source)
        {
            return check;
        }

        var query = SubscriptionAnswer.MixedQuery(context, address.Host, secure: true) with { IncludeRouting = probe.IsRouted };
        var set = await source.ReadSetAsync(subscription, address.Host, query, ct).ConfigureAwait(false);
        if (!ReferenceEquals(_state.Current, settings))
        {
            return null;
        }

        var body = probe.IsRouted
            ? SubscriptionAnswer.RenderMixedRouting(set, address.AbsolutePath, member).Body
            : SubscriptionAnswer.MixedBody(set, address.AbsolutePath, member);
        if (body is null)
        {
            return check;
        }

        var revision = SubscriptionAnswer.Revision(body);
        var managed = probe.IsRouted && set?.Routing?.Profiles.Any(profile => profile.Id == member) == true
            ? new[] { FeatureNames.Configs, ProfileRoutes.Feature, FeatureNames.Presets }
            : new[] { FeatureNames.Configs };
        return Compare(probe, revision, url, managed);
    }

    internal async Task<HelloSubscriptionVersion?> PersonalAsync(
        HttpContext context,
        HelloSubscriptionProbe probe,
        PersonalHelloTarget target,
        CancellationToken ct)
    {
        var settings = _state.Current;
        if (!settings.IsEnabled)
        {
            return null;
        }

        var request = SubscriptionAnswer.ReadPersonalAccess(context.Request, probe.Subscription!.Value);
        var source = _services.GetService<PersonalSubscriptionFeed>();
        var check = Check(HelloSubscriptionProbe.Personal, null);
        if (request is null || source is null)
        {
            return check;
        }

        var protocol = PersonalSelection.Parse(probe.Protocol);
        var selected = request with { Protocol = protocol };
        var snapshot = await source.ReadHelloAsync(selected, settings, target, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            return check;
        }

        var managed = new List<string>();
        if (snapshot.Routes)
        {
            managed.Add(ProfileRoutes.Feature);
        }
        if (snapshot.Presets)
        {
            managed.Add(FeatureNames.Presets);
        }

        var sections = managed.ToArray();
        return Compare(probe, snapshot.Revision, null, sections);
    }

    private static HelloSubscriptionVersion Check(string format, string? url) =>
        new(format, "check", null, url, []);

    private static HelloSubscriptionVersion Compare(
        HelloSubscriptionProbe probe,
        string revision,
        string? url,
        string[] managed)
    {
        var state = probe.Revision == revision ? "current" : "changed";
        return new HelloSubscriptionVersion(probe.Format!, state, revision, url, managed);
    }
}
