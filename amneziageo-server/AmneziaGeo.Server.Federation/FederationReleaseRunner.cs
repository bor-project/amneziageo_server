using System.Threading.Channels;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Updates;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record ReleaseSyncSetting(bool Automatic);

internal sealed record ReleaseSyncStatus(bool Automatic, string[] Sources, bool Running, FederationReleaseResult? Last);

internal sealed class ReleaseSyncState
{
    private sealed record Summary(string Directory, FederationReleaseResult Result);

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private Summary? _last;
    private int _busy;

    internal bool Running => Volatile.Read(ref _busy) != 0;

    internal bool Start() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    internal void Finish() => Volatile.Write(ref _busy, 0);

    internal void Wake() => _wake.Writer.TryWrite(true);

    internal ValueTask<bool> WaitAsync(CancellationToken ct) => _wake.Reader.ReadAsync(ct);

    internal void Report(ReleaseStore local, FederationReleaseResult result) =>
        Volatile.Write(ref _last, new Summary(local.Directory, result));

    internal FederationReleaseResult? Last(ReleaseStore local) =>
        Volatile.Read(ref _last) is { } last && last.Directory == local.Directory ? last.Result : null;
}

internal sealed class FederationReleaseRunner(FederationStore store, FederationSync sync, FederationOperations operations,
    FederationUpdateTransfer transfer, Func<ReleaseStore?> releases, ReleaseSyncState state, TimeProvider time, ILogger<FederationReleaseRunner> logger)
{
    private static string Flag(ReleaseStore local) => Path.Combine(local.Directory, ".federation-auto-sync");

    private static bool Automatic(ReleaseStore local) => new FileInfo(Flag(local)) is { Exists: true, LinkTarget: null };

    internal async Task<ReleaseSyncStatus?> StatusAsync(CancellationToken ct)
    {
        if (releases() is not { } local)
        {
            return null;
        }

        var peers = await SourcesAsync(false, ct).ConfigureAwait(false);
        var names = peers.Select(peer => new Uri(peer.Peer.HttpsAddress).Authority).Distinct().ToArray();
        return new ReleaseSyncStatus(Automatic(local), names, state.Running, state.Last(local));
    }

    internal async Task<ReleaseSyncStatus?> SetAsync(bool automatic, CancellationToken ct)
    {
        if (releases() is not { } local)
        {
            return null;
        }

        var path = Flag(local);
        if (automatic)
        {
            Directory.CreateDirectory(local.Directory);
            if (new FileInfo(path).LinkTarget is not null)
            {
                throw new IOException("Invalid synchronization settings file.");
            }

            using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        }
        else
        {
            File.Delete(path);
        }

        return await StatusAsync(ct).ConfigureAwait(false);
    }

    internal async Task RunAsync(bool scheduled, CancellationToken ct)
    {
        if (releases() is not { } local || scheduled && !Automatic(local) || !state.Start())
        {
            return;
        }

        try
        {
            var peers = await SourcesAsync(scheduled, ct).ConfigureAwait(false);
            if (peers.Length == 0)
            {
                return;
            }

            var cutoff = time.GetUtcNow() - FederationWorker.Interval;
            foreach (var peer in peers)
            {
                if (!scheduled || peer.LastAttemptAt is null || peer.LastAttemptAt < cutoff)
                {
                    await RefreshAsync(peer.Peer.Id, scheduled, cutoff, ct).ConfigureAwait(false);
                }
            }

            var result = await FederationReleaseSync.RunAsync(local, ReadAsync, DownloadAsync, logger, ct).ConfigureAwait(false);
            var current = await SourcesAsync(scheduled, ct).ConfigureAwait(false);
            if (current.Length > 0 && current.All(peer => peer.Error is not null))
            {
                var errors = current.Select(peer => new Uri(peer.Peer.HttpsAddress).Authority).Distinct().ToArray();
                result = result with { Failed = result.Failed + errors.Length, FailedIds = [.. result.FailedIds, .. errors] };
            }

            state.Report(local, result);
            logger.LogInformation("Release synchronization finished with {Downloaded} downloads, {Skipped} skipped, {Conflicts} conflicts and {Failed} failures",
                result.Downloaded, result.Skipped, result.Conflicts, result.Failed);
        }
        finally
        {
            state.Finish();
        }

        async Task<FederationReleaseSource[]> ReadAsync(CancellationToken token)
        {
            if (!ReferenceEquals(local, releases()) || scheduled && !Automatic(local))
            {
                return [];
            }

            var sources = await SourcesAsync(scheduled, token).ConfigureAwait(false);
            return [.. sources.Select(peer => new FederationReleaseSource(peer.Peer.Id,
                sync.Answer(peer).Exchange.Catalogs.SingleOrDefault(item => item is { Role: "updates", Available: true })?.Items ?? []))];
        }

        async Task DownloadAsync(Guid peer, FederationCatalogItem item, Stream stream, CancellationToken token)
        {
            if (!ReferenceEquals(local, releases()) || scheduled && !Automatic(local)
                || !await transfer.DownloadAsync(peer, item, stream, token).ConfigureAwait(false))
            {
                throw new IOException("The source did not return the authorized release file.");
            }
        }
    }

    private async Task<FederationExchangeState[]> SourcesAsync(bool scheduled, CancellationToken ct)
    {
        var peers = await store.ListExchangeAsync(ct).ConfigureAwait(false);
        return [.. peers.Where(peer => peer.Credentials is not null && (!scheduled || peer.Policy.AutomaticRefresh)
            && peer.Policy.Roles.Any(role => role.Role == "updates" && role.ReceiveCatalog)
            && FederationProtocol.Address(peer.Peer.HttpsAddress) is not null)];
    }

    private async Task RefreshAsync(Guid id, bool scheduled, DateTimeOffset cutoff, CancellationToken ct)
    {
        using var hold = await operations.HoldAsync(id, ct).ConfigureAwait(false);
        if (await store.FindExchangeAsync(id, ct).ConfigureAwait(false) is not { Credentials: { } link } peer
            || !peer.Policy.Roles.Any(role => role.Role == "updates" && role.ReceiveCatalog)
            || scheduled && (!peer.Policy.AutomaticRefresh || peer.LastAttemptAt >= cutoff))
        {
            return;
        }

        try
        {
            await sync.RefreshAsync(peer, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Release catalog refresh failed for {ServerId}", id);
            await store.RecordExchangeAttemptAsync(id, link.LinkId, time.GetUtcNow(), "unavailable", ct,
                peer.Policy.Revision).ConfigureAwait(false);
        }
    }
}

internal sealed class FederationReleaseWorker(IServiceScopeFactory scopes, ReleaseSyncState state,
    ILogger<FederationReleaseWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await state.WaitAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                var scope = scopes.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                {
                    await scope.ServiceProvider.GetRequiredService<FederationReleaseRunner>()
                        .RunAsync(true, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Automatic release synchronization failed");
            }
        }
    }
}

internal static class FederationReleaseServices
{
    internal static void AddReleaseSynchronization(this IServiceCollection services,
        Func<IServiceProvider, Func<ReleaseStore?>> factory)
    {
        services.AddSingleton(factory);
        services.AddSingleton<ReleaseSyncState>();
        services.AddScoped<FederationUpdateTransfer>();
        services.AddScoped<FederationReleaseRunner>();
        services.AddHostedService<FederationReleaseWorker>();
    }
}
