using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Federation;

namespace AmneziaGeo.Server.Api;

internal static class FederationChangeEndpoints
{
    internal static TBuilder NotifyPeers<TBuilder>(this TBuilder endpoints, params string[] roles)
        where TBuilder : IEndpointConventionBuilder =>
        endpoints.AddEndpointFilter(async (context, next) =>
        {
            var result = await next(context).ConfigureAwait(false);
            if (!HttpMethods.IsGet(context.HttpContext.Request.Method)
                && result is IStatusCodeHttpResult { StatusCode: null or >= 200 and < 300 }
                && !context.Arguments.OfType<ConfigRequest>().Any(request => request.Defer))
            {
                var changes = context.HttpContext.RequestServices.GetService<FederationChanges>();
                if (roles.Length > 0)
                {
                    changes?.Publish(roles);
                }
                else if (context.HttpContext.Request.RouteValues["role"] is string role && FederationProtocol.Known(role))
                {
                    changes?.Publish(role);
                }
            }

            return result;
        });
}
