namespace AmneziaGeo.Server.Api.Services;

internal sealed class HelloOfferBuilder
{
    private static readonly string Version = typeof(HelloOfferBuilder).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    private readonly SortedDictionary<string, object> _features = new(StringComparer.Ordinal);

    internal void Add(
        string name,
        object? arguments)
    {
        if (arguments is not null)
        {
            _features[name] = arguments;
        }
    }

    internal FeatureResponse Build(string client) =>
        new(FeatureNames.Server, Version, client, _features);
}
