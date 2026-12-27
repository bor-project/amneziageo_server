using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Status;
using AmneziaGeo.Server.Api.Proxies;
using AmneziaGeo.Server.Api.Configs;
using AmneziaGeo.Server.Api.Dns;
using AmneziaGeo.Server.Api.Rules;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Awg.Config;
using AmneziaGeo.Server.Core.Crypto;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Routing.Host;
using AmneziaGeo.Server.Routing.Outbound;

namespace AmneziaGeo.Server.Api.Outbounds;

/// <summary>
/// The routes the ways out of the host are managed through.
/// </summary>
public static partial class OutboundEndpoints
{
    /// <summary>
    /// Maps the outbound management routes.
    /// </summary>
    public static IEndpointRouteBuilder MapOutbounds(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        var reading = routes.MapGroup("/api/outbounds").RequireScope(Scopes.ReadState);
        reading.MapGet("/", ListAsync);
        reading.MapGet("/{id:long}", FindAsync);

        var writing = routes.MapGroup("/api/outbounds").RequireScope(Scopes.ManageRouting);
        writing.MapGet("/draft", Draft);
        writing.MapGet("/proxies", async (string host, int port, TransportProxyStore store, CancellationToken ct) =>
        {
            var proxies = await store.ForOutboundAsync(host, port, ct).ConfigureAwait(false);
            return Results.Ok(proxies.Select(one => new { one.Id, one.Name, one.Host, one.Port, one.AllowAnonymous }));
        });
        writing.MapPost("/keys", Keys);
        writing.MapPost("/cps/{profile}", ConfigEndpoints.SignatureProfile);
        writing.MapPost("/import", Import);
        writing.MapPost("/", AddAsync).AddEndpointFilter<UdpChangesFilter>().Recheck(ServiceChanges.Routing);
        writing.MapPut("/{id:long}", ChangeAsync).AddEndpointFilter<UdpChangesFilter>().Recheck(ServiceChanges.Routing);
        writing.MapPost("/{id:long}/switch", SwitchAsync).Recheck(ServiceChanges.Routing);
        writing.MapPost("/{id:long}/move", MoveAsync);
        writing.MapPost("/{id:long}/apply", ApplyAsync).Recheck(ServiceChanges.Routing);
        writing.MapPost("/{id:long}/probe", ProbeAsync).Recheck(ServiceChanges.Routing);
        writing.MapPost("/apply", SyncAsync).Recheck(ServiceChanges.Routing);
        writing.MapDelete("/{id:long}", RemoveAsync).Recheck(ServiceChanges.Routing);
        MapXrayOutbounds(writing);

        return routes;
    }

    private static async Task<IResult> ListAsync(
        HttpContext context,
        OutboundStore store,
        OutboundHost host,
        CancellationToken ct)
    {
        var found = await store.ListAsync(ct).ConfigureAwait(false);
        var states = host.States(found);
        var secrets = Secrets(context);

        return Results.Ok(found
            .Select((outbound, at) => OutboundAnswers.Outbound(outbound, states[at], secrets))
            .ToArray());
    }

    private static async Task<IResult> FindAsync(
        long id,
        HttpContext context,
        OutboundStore store,
        OutboundHost host,
        CancellationToken ct)
    {
        var found = await store.FindAsync(id, ct).ConfigureAwait(false);

        return found is null
            ? Refuse(StatusCodes.Status404NotFound, "unknown-outbound", $"there is no outbound under the number {id}")
            : Results.Ok(OutboundAnswers.Outbound(found, host.State(found), Secrets(context)));
    }

    private static IResult Draft(string? name, string? kind) =>
        Results.Ok(OutboundAnswers.Outbound(
            OutboundDefaults.Fresh(
                string.IsNullOrWhiteSpace(name) ? "out0" : name.Trim(),
                string.IsNullOrWhiteSpace(kind) ? OutboundKind.Wg : kind.Trim()),
            null,
            true));

    private static IResult Keys()
    {
        var pair = Curve25519.Create();

        return Results.Ok(new KeyPairResponse(pair.PrivateKey, pair.PublicKey));
    }

    private static async Task<IResult> Import(OutboundImportRequest request, AppDbContext db, CancellationToken ct)
    {
        var name = (request.Name ?? string.Empty).Trim();
        var result = OutboundImport.Read(request.Config, name);
        if (result.Outbound is not { } outbound)
        {
            return Refuse(StatusCodes.Status400BadRequest, result.Fault!.Code, result.Fault.Message);
        }
        if (name.Length == 0)
        {
            outbound = outbound with { Name = InterfaceNames.Suggest(outbound.Host, await ImportNames.ReadAsync(db, ct).ConfigureAwait(false), "out0") };
        }
        if (OutboundRules.CheckName(outbound.Name) is { } fault)
        {
            return Refuse(StatusCodes.Status400BadRequest, fault.Code, fault.Message);
        }
        if (await TunnelAddressConflicts.OutboundAsync(db, outbound, null, ct).ConfigureAwait(false) is { } conflict)
        {
            return AddressRefusal(conflict);
        }

        return Results.Ok(OutboundAnswers.Outbound(outbound, null, true) with { SuggestedDns = result.SuggestedDns });
    }

    private static async Task<IResult> AddAsync(
        OutboundRequest request,
        OutboundStore store,
        OutboundHost host,
        RouteApplier routes,
        CancellationToken ct)
    {
        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var result = await store.AddAsync(OutboundAnswers.Draft(request), ct).ConfigureAwait(false);
        if (!result.IsOk)
        {
            return Explain(result);
        }

        var state = await host.ApplyAsync(result.Record!, ct).ConfigureAwait(false);
        await FirewallAsync(store, host, routes, ct).ConfigureAwait(false);

        return Results.Created(
            $"/api/outbounds/{result.Record!.Id}",
            OutboundAnswers.Outbound(result.Record, state, true));
    }

    private static async Task<IResult> ProbeAsync(
        long id,
        OutboundStore store,
        OutboundHost host,
        ProbeRunner runner,
        LinkedDiscovery discovery,
        RouteApplier routes,
        CancellationToken ct)
    {
        var found = await store.FindAsync(id, ct).ConfigureAwait(false);
        if (found is null)
        {
            return Refuse(
                StatusCodes.Status404NotFound,
                "unknown-outbound",
                $"there is no outbound under the number {id}");
        }

        found = await discovery.RefreshAsync(found, ct).ConfigureAwait(false);
        var changed = await runner.RunAsync(found, ct).ConfigureAwait(false);
        var state = host.State(found);
        if (changed || state.Probe is { IsReached: false })
        {
            await routes.SettleAsync(ct).ConfigureAwait(false);
        }

        return Results.Ok(OutboundAnswers.State(state));
    }

    private static async Task<IResult> ChangeAsync(
        long id,
        OutboundRequest request,
        OutboundStore store,
        AppDbContext db,
        BalanceStore balancers,
        RouteStore rules,
        OutboundHost host,
        RouteApplier routes,
        CancellationToken ct)
    {
        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var (held, saved, failure) = await db.AloneAsync(SaveAsync, ct).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        if (held is not null && held.Name != saved!.Name)
        {
            await host.WithdrawAsync(held, ct).ConfigureAwait(false);
        }

        var state = await host.ApplyAsync(saved!, ct).ConfigureAwait(false);
        await FirewallAsync(store, host, routes, ct).ConfigureAwait(false);
        return Results.Ok(OutboundAnswers.Outbound(saved!, state, true));

        async Task<(OutboundConfig? Held, OutboundConfig? Saved, IResult? Failure)> SaveAsync()
        {
            var held = await store.FindAsync(id, ct).ConfigureAwait(false);
            if (held is not null
                && request.Balancers is { } holders
                && await balancers.RefuseHoldersAsync(held.Name, holders, ct).ConfigureAwait(false) is { } refusal)
            {
                return (null, null, Refuse(StatusCodes.Status400BadRequest, refusal.Code, refusal.Message));
            }

            if (held is not null
                && request.Rules is { } leaving
                && await rules.RefuseLeavingAsync(held.Name, leaving, ct).ConfigureAwait(false) is { } refused)
            {
                return (null, null, Refuse(StatusCodes.Status400BadRequest, refused.Code, refused.Message));
            }

            if (held is not null && request.RuleLinks is { Count: > 0 } links)
            {
                if (request.Rules is not null)
                {
                    return (null, null, Refuse(StatusCodes.Status400BadRequest, "incomplete", "send one set of rule changes"));
                }

                if (await rules.CheckLinksAsync(held.Name, links, ct).ConfigureAwait(false) is { } invalid)
                {
                    return (null, null, Refuse(StatusCodes.Status400BadRequest, invalid.Code, invalid.Message));
                }
            }

            var result = await store.ChangeAsync(id, OutboundAnswers.Draft(request, held), ct).ConfigureAwait(false);
            if (!result.IsOk)
            {
                return (null, null, Explain(result));
            }

            if (request.Balancers is not null)
            {
                await balancers.HoldAsync(result.Record!.Name, request.Balancers, ct).ConfigureAwait(false);
            }

            if (request.Rules is not null)
            {
                await rules.LeaveThroughAsync(result.Record!.Name, request.Rules, ct).ConfigureAwait(false);
            }

            if (held is not null && request.RuleLinks is { Count: > 0 } changes)
            {
                await rules.ChangeLinksAsync(held.Name, result.Record!.Name, changes, ct).ConfigureAwait(false);
            }

            return (held, result.Record, null);
        }
    }

    private static async Task<IResult> SwitchAsync(
        long id,
        OutboundSwitchRequest request,
        OutboundStore store,
        OutboundHost host,
        RouteApplier routes,
        CancellationToken ct)
    {
        if (request.On is not { } on)
        {
            return Refuse(StatusCodes.Status400BadRequest, "incomplete", "a switch needs the on field");
        }

        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var result = await store.SwitchAsync(id, on, ct).ConfigureAwait(false);
        if (!result.IsOk)
        {
            return Explain(result);
        }

        var state = await host.ApplyAsync(result.Record!, ct).ConfigureAwait(false);
        await FirewallAsync(store, host, routes, ct).ConfigureAwait(false);

        return Results.Ok(OutboundAnswers.Outbound(result.Record!, state, true));
    }

    private static async Task<IResult> MoveAsync(
        long id,
        OutboundMoveRequest request,
        OutboundStore store,
        OutboundHost host,
        CancellationToken ct)
    {
        var result = await store.MoveAsync(id, request.Up, ct, request.TargetId).ConfigureAwait(false);

        return result.IsOk
            ? Results.Ok(OutboundAnswers.Outbound(result.Record!, host.State(result.Record!), true))
            : Explain(result);
    }

    private static async Task<IResult> RemoveAsync(
        long id,
        OutboundStore store,
        OutboundHost host,
        RouteApplier routes,
        CancellationToken ct)
    {
        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var result = await store.RemoveAsync(id, ct).ConfigureAwait(false);
        if (!result.IsOk)
        {
            return Explain(result);
        }

        await host.WithdrawAsync(result.Record!, ct).ConfigureAwait(false);
        await FirewallAsync(store, host, routes, ct).ConfigureAwait(false);

        return Results.NoContent();
    }

    private static async Task<IResult> ApplyAsync(long id, OutboundStore store, OutboundHost host, RouteApplier routes, CancellationToken ct)
    {
        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var found = await store.FindAsync(id, ct).ConfigureAwait(false);
        if (found is null)
        {
            return Refuse(StatusCodes.Status404NotFound, "unknown-outbound", $"there is no outbound under the number {id}");
        }

        var state = await host.ApplyAsync(found, ct).ConfigureAwait(false);
        await FirewallAsync(store, host, routes, ct).ConfigureAwait(false);

        return Results.Ok(OutboundAnswers.Outbound(found, state, true));
    }

    private static async Task<IResult> SyncAsync(OutboundStore store, OutboundHost host, RouteApplier routes, CancellationToken ct)
    {
        using var hold = await host.HoldAsync(ct).ConfigureAwait(false);
        var found = await store.ListAsync(ct).ConfigureAwait(false);
        try
        {
            var states = await host.SyncAsync(found, ct).ConfigureAwait(false);
            await routes.SettleAsync(ct).ConfigureAwait(false);

            return Results.Ok(found
                .Select((outbound, at) => OutboundAnswers.Outbound(outbound, states[at], true))
                .ToArray());
        }
        catch (HostNetworkException ex)
        {
            return Refuse(StatusCodes.Status409Conflict, "host-refused", ex.Message);
        }
    }

    private static async Task FirewallAsync(OutboundStore store, OutboundHost host, RouteApplier routes, CancellationToken ct)
    {
        try
        {
            await host.FirewallAsync(await store.ListAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
        catch (HostNetworkException)
        {
        }

        await routes.SettleAsync(ct).ConfigureAwait(false);
    }

    private static bool Secrets(HttpContext context) => context.Caller()?.Holds(Scopes.ManageRouting) == true;

    private static IResult Explain(OutboundResult result) => result.AddressConflict is { } conflict
        ? AddressRefusal(conflict) : Refuse(Status(result.Outcome), result.Code, result.Message);

    private static IResult AddressRefusal(TunnelAddressConflict conflict) =>
        Results.Conflict(new { error = TunnelAddressConflict.Error, message = conflict.Describe(), conflict });

    private static int Status(OutboundOutcome outcome) => outcome switch
    {
        OutboundOutcome.Unknown => StatusCodes.Status404NotFound,
        OutboundOutcome.NameTaken or OutboundOutcome.NoMark => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status400BadRequest,
    };

    private static IResult Refuse(int status, string error, string message) =>
        Results.Json(new Failure(error, message), statusCode: status);
}
