using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Server.Dal;
using AmneziaGeo.Server.Geo;
using AmneziaGeo.Server.Geo.Files;
using AmneziaGeo.Server.Geo.Format;
using AmneziaGeo.Server.Subscriptions;

namespace AmneziaGeo.Server.Api.Geo;

internal sealed class SubscriptionGeo : ISubscriptionGeo, ISubscriptionGeoDownloads
{
    private sealed record Manifest(string Inputs, SubscriptionGeoFiles Files, string? Previous);

    private readonly IServiceScopeFactory _scopes;
    private readonly DiskGeoFiles _files;
    private readonly TimeProvider _clock;
    private readonly ILogger<SubscriptionGeo> _logger;
    private readonly SemaphoreSlim _builder = new(1, 1);
    private readonly string _manifest;
    private Manifest? _current;
    private string? _invalid;

    /// <summary>
    /// ctor
    /// </summary>
    public SubscriptionGeo(
        IServiceScopeFactory scopes,
        DiskGeoFiles files,
        ILogger<SubscriptionGeo> logger,
        TimeProvider? clock = null)
    {
        _scopes = scopes;
        _files = files;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _manifest = Path.Combine(files.ArchivePath, "current.json");
        _current = Restore();
    }

    public async Task<SubscriptionGeoFiles?> ReadAsync(CancellationToken ct)
    {
        await _builder.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var scope = _scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<GeoStore>();
            var sources = await store.ListAsync(ct).ConfigureAwait(false);
            var inputs = Fingerprint(sources);
            if (_current?.Inputs != inputs && _invalid != inputs || _current is not null && !Complete(_current.Files))
            {
                await RefreshAsync(store, sources, inputs, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Cannot publish subscription geo files");
        }
        finally
        {
            _builder.Release();
        }

        var files = Volatile.Read(ref _current)?.Files;
        return files is not null && (files.IpKeys.Length != 0 || files.SiteKeys.Length != 0)
            && Complete(files) ? files : null;
    }

    public Stream? Open(string revision, string kind)
    {
        var current = Volatile.Read(ref _current);
        if (current is null || kind is not (GeoKind.Ip or GeoKind.Site)
            || !SubscriptionGeoFiles.ValidRevision(revision)
            || revision != current.Files.Revision && revision != current.Previous)
        {
            return null;
        }

        var path = FilePath(revision, kind);
        try
        {
            var share = FileShare.Read | FileShare.Delete;
            var stream = File.Open(path, FileMode.Open, FileAccess.Read, share);
            if (stream.Length != 0)
            {
                return stream;
            }

            stream.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Cannot open subscription geo file");
            return null;
        }
    }

    private async Task RefreshAsync(
        GeoStore store,
        IReadOnlyList<GeoSource> sources,
        string inputs,
        CancellationToken ct)
    {
        Directory.CreateDirectory(_files.ArchivePath);
        var ip = Pending(GeoKind.Ip);
        var site = Pending(GeoKind.Site);
        try
        {
            var ranges = await MergeAsync(ip, GeoKind.Ip, sources, ct).ConfigureAwait(false);
            var domains = await MergeAsync(site, GeoKind.Site, sources, ct).ConfigureAwait(false);
            var latest = await store.ListAsync(ct).ConfigureAwait(false);
            if (Fingerprint(latest) != inputs)
            {
                return;
            }

            var hashes = Encoding.ASCII.GetBytes(ranges.Hash + domains.Hash);
            var digest = SHA256.HashData(hashes);
            var revision = Convert.ToHexStringLower(digest);
            var previous = _current?.Files;
            var unchanged = previous?.Revision == revision;
            var updated = unchanged ? previous!.Updated : NextUpdate(previous);
            var files = new SubscriptionGeoFiles(revision, ranges.Keys, domains.Keys, updated);
            var old = unchanged ? _current?.Previous : previous?.Revision;
            var next = new Manifest(inputs, files, old);
            var pending = _manifest + ".part";
            var metadata = JsonSerializer.SerializeToUtf8Bytes(next);
            await File.WriteAllBytesAsync(pending, metadata, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (!unchanged || !Complete(files))
            {
                var ipPath = FilePath(revision, GeoKind.Ip);
                var sitePath = FilePath(revision, GeoKind.Site);
                File.Move(ip, ipPath, overwrite: true);
                File.Move(site, sitePath, overwrite: true);
            }

            File.Move(pending, _manifest, overwrite: true);
            var expired = _current?.Previous;
            Volatile.Write(ref _current, next);
            _invalid = null;
            if (expired is not null && expired != old && expired != revision)
            {
                var oldIp = FilePath(expired, GeoKind.Ip);
                var oldSite = FilePath(expired, GeoKind.Site);
                File.Delete(oldIp);
                File.Delete(oldSite);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException or EndOfStreamException)
        {
            _logger.LogWarning(ex, "Cannot merge invalid subscription geo files");
            _invalid = inputs;
        }
        finally
        {
            File.Delete(ip);
            File.Delete(site);
            var pending = _manifest + ".part";
            File.Delete(pending);
        }
    }

    private async Task<(string[] Keys, string Hash)> MergeAsync(
        string path,
        string kind,
        IReadOnlyList<GeoSource> sources,
        CancellationToken ct)
    {
        using var output = File.Create(path);
        var keys = await GeoArchive.WriteAsync(output, kind, sources, _files, ct).ConfigureAwait(false);
        output.Position = 0;
        var hash = await SHA256.HashDataAsync(output, ct).ConfigureAwait(false);
        var digest = Convert.ToHexStringLower(hash);
        return (keys, digest);
    }

    private DateTimeOffset NextUpdate(SubscriptionGeoFiles? previous)
    {
        var now = _clock.GetUtcNow();
        if (previous is null || now.ToUnixTimeSeconds() > previous.Updated.ToUnixTimeSeconds())
        {
            return now;
        }

        return previous.Updated.AddSeconds(1);
    }

    private string Fingerprint(IReadOnlyList<GeoSource> sources)
    {
        var inputs = sources.Where(source => source.IsEnabled).OrderBy(source => source.Position).Select(source =>
        {
            var metadata = _files.Metadata(source.Name);
            return new
            {
                source.Name,
                source.Kind,
                source.Sha256,
                source.Size,
                Length = metadata.Exists ? metadata.Length : -1,
                Modified = metadata.LastWriteTimeUtc.Ticks
            };
        });
        var data = JsonSerializer.SerializeToUtf8Bytes(inputs);
        var digest = SHA256.HashData(data);
        return Convert.ToHexStringLower(digest);
    }

    private Manifest? Restore()
    {
        if (!File.Exists(_manifest))
        {
            return null;
        }

        try
        {
            var data = File.ReadAllBytes(_manifest);
            var current = JsonSerializer.Deserialize<Manifest>(data);
            if (current?.Files is { IpKeys: not null, SiteKeys: not null } files
                && SubscriptionGeoFiles.ValidRevision(files.Revision)
                && (current.Previous is null || SubscriptionGeoFiles.ValidRevision(current.Previous))
                && Complete(files))
            {
                return current;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Cannot restore subscription geo files");
        }

        return null;
    }

    private bool Complete(SubscriptionGeoFiles files)
    {
        var ip = FilePath(files.Revision, GeoKind.Ip);
        var site = FilePath(files.Revision, GeoKind.Site);
        return File.Exists(ip) && File.Exists(site);
    }

    private string FilePath(string revision, string kind)
    {
        var name = $"{revision}.{kind}.dat";
        return Path.Combine(_files.ArchivePath, name);
    }

    private string Pending(string kind)
    {
        var name = $"{kind}.part";
        return Path.Combine(_files.ArchivePath, name);
    }
}
