using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection.Extensions;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Updates;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed class ReleaseSyncState
{
    private sealed record Summary(string Directory, FederationReleaseResult Result);

    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private Summary? _last;
    private int _busy;
    private int _pending;
    private volatile bool _watching;
    private long _nextCheck;

    internal GitHubCatalogs? Catalogs { get; set; }

    internal void Invalidate()
    {
        Volatile.Write(ref _last, null);
        Catalogs = null;
        Volatile.Write(ref _nextCheck, 0);
    }

    internal bool Due(DateTimeOffset now) => now.UtcTicks >= Volatile.Read(ref _nextCheck);

    internal void Schedule(DateTimeOffset now)
    {
        var next = now.AddHours(1);
        Volatile.Write(ref _nextCheck, next.UtcTicks);
    }

    internal bool Running => Volatile.Read(ref _busy) != 0 || Volatile.Read(ref _pending) != 0;

    internal bool Start() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    internal void Finish() => Volatile.Write(ref _busy, 0);

    internal void Wake()
    {
        if (_watching)
        {
            Volatile.Write(ref _pending, 1);
        }

        _wake.Writer.TryWrite(true);
    }

    internal void Dequeued() => Volatile.Write(ref _pending, 0);

    internal ValueTask<bool> WaitAsync(CancellationToken ct)
    {
        _watching = true;
        return _wake.Reader.ReadAsync(ct);
    }

    internal void Report(ReleaseStore local, FederationReleaseResult result) =>
        Volatile.Write(ref _last, new Summary(local.Directory, result));

    internal FederationReleaseResult? Last(ReleaseStore local) =>
        Volatile.Read(ref _last) is { } last && last.Directory == local.Directory ? last.Result : null;
}

internal sealed record GitHubCatalogs(
    GitHubReleaseFeed Feed,
    GitHubReleaseSource[] Sources,
    FederationReleaseSource[] Offers,
    string[] Failures);

internal sealed class FederationReleaseRunner
{
    private readonly FederationStore store;
    private readonly FederationSync sync;
    private readonly FederationOperations operations;
    private readonly FederationUpdateTransfer transfer;
    private readonly Func<ReleaseStore?> releases;
    private readonly ReleaseSyncState state;
    private readonly TimeProvider time;
    private readonly ILogger<FederationReleaseRunner> logger;
    private readonly ReleaseSyncConfiguration configuration;
    private readonly GitHubReleaseFeed github;
    private readonly FederationChanges? changes;

    /// <summary>
    /// ctor
    /// </summary>
    public FederationReleaseRunner(
        FederationStore store,
        FederationSync sync,
        FederationOperations operations,
        FederationUpdateTransfer transfer,
        Func<ReleaseStore?> releases,
        ReleaseSyncState state,
        TimeProvider time,
        ILogger<FederationReleaseRunner> logger,
        ReleaseSyncConfiguration configuration,
        GitHubReleaseFeed github,
        FederationChanges? changes = null)
    {
        this.store = store;
        this.sync = sync;
        this.operations = operations;
        this.transfer = transfer;
        this.releases = releases;
        this.state = state;
        this.time = time;
        this.logger = logger;
        this.configuration = configuration;
        this.github = github;
        this.changes = changes;
    }

    internal async Task<ReleaseSyncStatus> StatusAsync(CancellationToken ct)
    {
        var local = releases();
        var options = await configuration.ReadAsync(ct).ConfigureAwait(false);
        var peers = await SourcesAsync(ct).ConfigureAwait(false);
        var names = peers.Select(peer => new Uri(peer.Peer.HttpsAddress).Authority).Distinct().ToArray();
        var last = local is null ? null : state.Last(local);
        var canRestore = options.Previous is not null;
        var available = local is not null;
        var linkedOnly = local?.LinkedOnly == true;
        var preset = configuration.Preset();
        return new ReleaseSyncStatus(options.Automatic, names, state.Running, last, options.Github, canRestore, available, linkedOnly, preset);
    }

    internal async Task<ReleaseSyncStatus?> SetAsync(bool automatic, CancellationToken ct)
    {
        var update = new ReleaseSyncSetting(automatic);
        var problem = await configuration.ChangeAsync(update, false, ct).ConfigureAwait(false);
        return problem is null ? await StatusAsync(ct).ConfigureAwait(false) : null;
    }

    internal async Task RunAsync(bool scheduled, CancellationToken ct)
    {
        var local = releases();
        var started = local is not null && state.Start();
        if (scheduled)
        {
            state.Dequeued();
        }

        if (!started || local is null)
        {
            return;
        }

        try
        {
            var options = await configuration.ReadAsync(ct).ConfigureAwait(false);
            var now = time.GetUtcNow();
            if (scheduled && !options.Scheduled)
            {
                state.Schedule(now);
                return;
            }

            var sources = scheduled ? options.Github.Where(source => source.Automatic ?? options.Automatic).ToArray() : options.Github;
            var peers = scheduled && !options.Automatic ? [] : await SourcesAsync(ct).ConfigureAwait(false);
            if (peers.Length == 0 && sources.Length == 0)
            {
                state.Schedule(now);
                return;
            }

            var catalogs = state.Catalogs;
            if (!scheduled || state.Due(now) || catalogs is null || !catalogs.Sources.SequenceEqual(sources))
            {
                catalogs = await ReadGitHubAsync(sources, ct).ConfigureAwait(false);
                state.Catalogs = catalogs;
                state.Schedule(now);
            }

            var cutoff = time.GetUtcNow() - FederationWorker.Interval;
            foreach (var peer in peers)
            {
                if (!scheduled || peer.LastAttemptAt is null || peer.LastAttemptAt < cutoff)
                {
                    await RefreshAsync(peer.Peer.Id, scheduled, cutoff, ct).ConfigureAwait(false);
                }
            }

            await SynchronizeAsync(local, options, catalogs, scheduled, ct).ConfigureAwait(false);
        }
        finally
        {
            state.Finish();
        }
    }

    private async Task<GitHubCatalogs> ReadGitHubAsync(GitHubReleaseSource[] sources, CancellationToken ct)
    {
        var offers = new List<FederationReleaseSource>();
        var failures = new List<string>();
        foreach (var source in sources)
        {
            try
            {
                var catalog = await github.ReadAsync(source, ct).ConfigureAwait(false);
                offers.Add(catalog);
                foreach (var channel in github.FailedChannels(catalog.ServerId))
                {
                    var failure = source.Url["https://".Length..] + ":" + channel;
                    failures.Add(failure);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException or System.Text.Json.JsonException)
            {
                var repository = source.Url["https://".Length..];
                logger.LogWarning(ex, "Could not read the GitHub release catalog for {Repository}", repository);
                failures.Add(repository);
            }
        }

        return new GitHubCatalogs(github, sources, [.. offers], [.. failures]);
    }

    private async Task SynchronizeAsync(
        ReleaseStore local,
        ReleaseSyncOptions options,
        GitHubCatalogs catalogs,
        bool scheduled,
        CancellationToken ct)
    {
        var result = await FederationReleaseSync.RunAsync(local, ReadAsync, DownloadAsync, logger, ct).ConfigureAwait(false);
        var current = await SourcesAsync(ct).ConfigureAwait(false);
        var errors = catalogs.Failures.ToList();
        if (catalogs.Offers.Length == 0 && current.Length > 0 && current.All(peer => peer.Error is not null))
        {
            var unavailable = current.Select(peer => new Uri(peer.Peer.HttpsAddress).Authority).Distinct();
            errors.AddRange(unavailable);
        }

        if (errors.Count != 0)
        {
            result = result with { Failed = result.Failed + errors.Count, FailedIds = [.. result.FailedIds, .. errors] };
        }

        state.Report(local, result);
        if (result.Downloaded > 0)
        {
            changes?.Publish("updates");
        }

        logger.LogInformation("Release synchronization finished with {Downloaded} downloads, {Skipped} skipped, {Conflicts} conflicts and {Failed} failures",
            result.Downloaded, result.Skipped, result.Conflicts, result.Failed);

        async Task<bool> IsCurrentAsync(CancellationToken token)
        {
            var currentOptions = await configuration.ReadAsync(token).ConfigureAwait(false);
            return ReferenceEquals(local, releases()) && (!scheduled || currentOptions.Scheduled && currentOptions.Automatic == options.Automatic)
                && options.Github.SequenceEqual(currentOptions.Github);
        }

        async Task<FederationReleaseSource[]> ReadAsync(CancellationToken token)
        {
            if (!await IsCurrentAsync(token).ConfigureAwait(false))
            {
                return [];
            }

            if (scheduled && !options.Automatic)
            {
                return [.. catalogs.Offers];
            }

            var sources = await SourcesAsync(token).ConfigureAwait(false);
            return [.. catalogs.Offers, .. sources.Select(peer => new FederationReleaseSource(peer.Peer.Id,
                sync.Answer(peer).Exchange.Catalogs.SingleOrDefault(item => item is { Role: "updates", Available: true })?.Items ?? []))];
        }

        async Task DownloadAsync(Guid peer, FederationCatalogItem item, Stream stream, CancellationToken token)
        {
            if (!await IsCurrentAsync(token).ConfigureAwait(false))
            {
                throw new IOException("The release source changed.");
            }

            if (catalogs.Offers.Any(source => source.ServerId == peer))
            {
                await catalogs.Feed.DownloadAsync(peer, item, stream, token).ConfigureAwait(false);
                return;
            }

            if (!await transfer.DownloadAsync(peer, item, stream, token).ConfigureAwait(false))
            {
                throw new IOException("The source did not return the authorized release file.");
            }
        }
    }

    private async Task<FederationExchangeState[]> SourcesAsync(CancellationToken ct)
    {
        var peers = await store.ListExchangeAsync(ct).ConfigureAwait(false);
        return [.. peers.Where(peer => peer.Credentials is not null
            && peer.Policy.Roles.Any(role => role.Role == "updates" && role.ReceiveCatalog)
            && FederationProtocol.Address(peer.Peer.HttpsAddress) is not null)];
    }

    private async Task RefreshAsync(Guid id, bool scheduled, DateTimeOffset cutoff, CancellationToken ct)
    {
        using var hold = await operations.HoldAsync(id, ct).ConfigureAwait(false);
        if (await store.FindExchangeAsync(id, ct).ConfigureAwait(false) is not { Credentials: { } link } peer
            || !peer.Policy.Roles.Any(role => role.Role == "updates" && role.ReceiveCatalog)
            || scheduled && peer.LastAttemptAt >= cutoff)
        {
            return;
        }

        try
        {
            await sync.RefreshAsync(peer, ct, scheduled).ConfigureAwait(false);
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
                state.Dequeued();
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
        services.AddMemoryCache();
        services.AddHttpClient<GitHubReleaseFeed>(client => client.Timeout = TimeSpan.FromMinutes(2))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });
        services.TryAddScoped<ClientUpdateStore>();
        services.AddScoped<ReleaseSyncConfiguration>();
        services.AddScoped<FederationUpdateTransfer>();
        services.AddScoped<FederationReleaseRunner>();
        services.AddHostedService<FederationReleaseWorker>();
    }
}
