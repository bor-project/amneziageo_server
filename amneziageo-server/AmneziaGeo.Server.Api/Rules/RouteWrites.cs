namespace AmneziaGeo.Server.Api.Rules;

internal interface IRouteWriteGuard
{
    Task<T> SaveAsync<T>(
        Func<Task<T>> save,
        Func<T, bool> changed,
        CancellationToken ct);
}

internal sealed record RouteWriteFailure(
    string Error,
    string Message,
    long? Rule,
    string Reason,
    string Detail);

internal sealed class RouteWriteRejected : Exception
{
    public RouteWriteFailure Failure { get; }

    /// <summary>
    /// ctor
    /// </summary>
    internal RouteWriteRejected(RouteWriteFailure failure) : base(failure.Message)
    {
        Failure = failure;
    }
}

internal static class RouteWrites
{
    internal static Task<T> SaveAsync<T>(
        IRouteWriteGuard? guard,
        Func<Task<T>> save,
        Func<T, bool> changed,
        CancellationToken ct) =>
        guard is null ? save() : guard.SaveAsync(save, changed, ct);

    internal static async ValueTask<object?> HandleAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        try
        {
            return await next(context).ConfigureAwait(false);
        }
        catch (RouteWriteRejected ex)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<RouteWriteRejected>>();
            logger.LogWarning(ex, "Rejected routing change for rule {Rule} ({Reason})", ex.Failure.Rule, ex.Failure.Reason);
            return Results.Conflict(ex.Failure);
        }
    }
}
