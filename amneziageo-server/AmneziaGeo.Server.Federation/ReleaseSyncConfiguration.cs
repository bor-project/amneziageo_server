using System.Text.Json;
using AmneziaGeo.Server.Core.Panel;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Updates;

namespace AmneziaGeo.Server.Api.Federation;

internal sealed record ReleaseSyncSetting(
    bool Automatic,
    GitHubReleaseSource[]? Github = null,
    bool? LinkedOnly = null);

internal sealed record ReleaseSyncStatus(
    bool Automatic,
    string[] Sources,
    bool Running,
    FederationReleaseResult? Last,
    GitHubReleaseSource[] Github,
    bool CanRestore,
    bool Available,
    bool LinkedOnly = false,
    ReleasePreset? Preset = null);

internal sealed record ReleaseSyncSnapshot(ClientUpdateSettings Server, bool Automatic, GitHubReleaseSource[] Github);

internal sealed record ReleaseSyncOptions(
    bool Automatic,
    GitHubReleaseSource[] Github,
    ReleaseSyncSnapshot? Previous = null)
{
    internal bool Scheduled => Automatic || Github.Any(source => source.Automatic == true);
}

internal interface IReleaseSettingsHost
{
    Task<IResult?> ApplyAsync(ClientUpdateSettings settings, CancellationToken ct);
}

internal sealed class ReleaseSyncConfiguration
{
    internal const string Official = "https://github.com/bor-project/amneziageo";
    private const int SourceLimit = 8;
    private readonly ClientUpdateStore _store;
    private readonly Func<ReleaseStore?> _releases;
    private readonly ReleaseSyncState _state;
    private readonly ILogger<ReleaseSyncConfiguration> _logger;
    private readonly IReleaseSettingsHost? _host;

    /// <summary>
    /// ctor
    /// </summary>
    public ReleaseSyncConfiguration(
        ClientUpdateStore store,
        Func<ReleaseStore?> releases,
        ReleaseSyncState state,
        ILogger<ReleaseSyncConfiguration> logger,
        IReleaseSettingsHost? host = null)
    {
        _store = store;
        _releases = releases;
        _state = state;
        _logger = logger;
        _host = host;
    }

    internal async Task<ReleaseSyncOptions> ReadAsync(CancellationToken ct)
    {
        var current = await _store.ReadWithSyncAsync(ct).ConfigureAwait(false);
        return Options(current.Sync);
    }

    private ReleaseSyncOptions Options(string? json)
    {
        if (json is not null)
        {
            return JsonSerializer.Deserialize<ReleaseSyncOptions>(json)
                ?? throw new InvalidDataException("Invalid release synchronization settings.");
        }

        var local = _releases();
        if (local is null)
        {
            return new ReleaseSyncOptions(false, []);
        }

        var flag = Path.Combine(local.Directory, ".federation-auto-sync");
        var automatic = new FileInfo(flag) is { Exists: true, LinkTarget: null };
        return new ReleaseSyncOptions(automatic, []);
    }

    internal async Task<IResult?> ChangeAsync(
        ReleaseSyncSetting? update,
        bool restore,
        CancellationToken ct)
    {
        if (!_state.Start())
        {
            return Busy();
        }

        var wake = false;
        try
        {
            var (held, json) = await _store.ReadWithSyncAsync(ct).ConfigureAwait(false);
            var options = Options(json);
            var next = held;
            if (update is not null)
            {
                if (_releases() is null && (update.Github is null || update.LinkedOnly is not null))
                {
                    return Failure("updates-off", "The local update server is unavailable.", 409);
                }

                if (update.LinkedOnly is { } linkedOnly)
                {
                    if (_host is not null)
                    {
                        return InvalidSource();
                    }

                    next = held with { LinkedOnly = linkedOnly };
                }

                var sources = update.Github ?? options.Github;
                if (Normalize(sources) is not { } valid || valid.Count(source => source.IsDefault) > 1)
                {
                    return InvalidSource();
                }

                if (update.Github is null && update.Automatic != options.Automatic)
                {
                    valid = valid.Select(source => source with { Automatic = null }).ToArray();
                }

                options = options with { Automatic = update.Automatic, Github = valid };
            }
            else if (restore)
            {
                if (options.Previous is not { } backup)
                {
                    return Failure("updates-no-restore", "No previous configuration is available.", 409);
                }

                next = _host is null ? held : backup.Server with { LinkedOnly = held.LinkedOnly };
                options = new ReleaseSyncOptions(backup.Automatic, backup.Github);
            }
            else
            {
                var preset = Preset();
                var defaults = ApplyPreset(options, preset);
                if (defaults.Github.Length > SourceLimit)
                {
                    return InvalidSource();
                }

                var backup = options.Previous ?? new ReleaseSyncSnapshot(held, options.Automatic, options.Github);
                var adding = defaults.Github.Length > options.Github.Length;
                options = defaults with { Previous = backup };
                if (adding && _host is not null && _releases() is null)
                {
                    next = LocalDefaults(held);
                }
            }

            var serialized = JsonSerializer.Serialize(options);
            if (json == serialized && next == held && (update is not null || _releases() is not null))
            {
                return null;
            }

            var apply = update is null && _host is not null && next != held;
            if (apply && await _host!.ApplyAsync(next, ct).ConfigureAwait(false) is { } problem)
            {
                return problem;
            }

            try
            {
                await _store.SaveAsync(next, CancellationToken.None, serialized).ConfigureAwait(false);
            }
            catch (Exception ex) when (apply)
            {
                _logger.LogError(ex, "Could not save release synchronization settings");
                if (await _host!.ApplyAsync(held, CancellationToken.None).ConfigureAwait(false) is not null)
                {
                    _logger.LogError("Could not restore the previous update server");
                }

                throw;
            }

            if (_host is null && _releases() is { } standalone)
            {
                standalone.LinkedOnly = next.LinkedOnly;
            }

            _state.Invalidate();
            wake = options.Scheduled && _releases() is not null;
            return null;
        }
        finally
        {
            _state.Finish();
            if (wake)
            {
                _state.Wake();
            }
        }
    }

    private static ClientUpdateSettings LocalDefaults(ClientUpdateSettings held)
    {
        var local = held.Own ? held : ClientUpdateDefaults.Settings;
        var path = local.Path.Length > 0 ? local.Path : PanelDefaults.FreshPath();
        var token = local.Token.Length > 0 ? local.Token : UpdateToken.Make();
        return local with
        {
            IsEnabled = true,
            Default = true,
            Address = string.Empty,
            Path = path,
            Token = token,
            LinkedOnly = held.LinkedOnly,
            AdditionalSources = held.AdditionalSources,
        };
    }

    internal ReleasePreset Preset()
    {
        var directory = _host is null ? _releases()?.Directory : Path.GetDirectoryName(_store.DatabaseFile);
        return ReleasePreset.Read(directory);
    }

    internal static ReleaseSyncOptions ApplyPreset(
        ReleaseSyncOptions options,
        ReleasePreset preset)
    {
        var items = options.Github.ToList();
        var index = items.FindIndex(source => source.IsDefault);
        var matching = items.FindIndex(source => source.Url.Equals(preset.Source.Url, StringComparison.OrdinalIgnoreCase));
        if (matching >= 0)
        {
            if (index >= 0 && index != matching)
            {
                items[index] = items[index] with { IsDefault = false };
            }

            index = matching;
        }
        var automatic = options.Github.Length == 0 ? preset.Automatic : options.Automatic;
        var source = preset.Source with { IsDefault = true, Automatic = preset.Automatic == automatic ? null : preset.Automatic };
        if (index >= 0)
        {
            items[index] = source;
        }
        else
        {
            items.Add(source);
        }

        return options with { Automatic = automatic, Github = [.. items] };
    }

    private static GitHubReleaseSource[]? Normalize(GitHubReleaseSource[] sources)
    {
        if (sources.Length > SourceLimit)
        {
            return null;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<GitHubReleaseSource>();
        foreach (var source in sources)
        {
            if (source is null || !source.Stable && !source.Beta ||
                GitHubReleaseSource.Normalize(source.Url) is not { } url || !names.Add(url))
            {
                return null;
            }

            var normalized = source with { Url = url };
            result.Add(normalized);
        }

        return [.. result];
    }

    internal static IResult Busy() =>
        Failure("updates-sync-busy", "Release synchronization is busy.", 409);

    private static IResult InvalidSource() =>
        Failure("updates-github-source", "Select a channel and up to eight distinct public GitHub repositories.", 400);

    private static IResult Failure(string code, string message, int status)
    {
        var error = new UpdateFailure(code, message);
        return Results.Json(error, statusCode: status);
    }
}
