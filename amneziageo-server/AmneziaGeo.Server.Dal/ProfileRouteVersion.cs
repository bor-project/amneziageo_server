using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

public sealed class ProfileRouteVersion
{
    public required string Id { get; set; }
    public required string Revision { get; set; }
    public long Updated { get; set; }
}

public sealed class ProfileRouteVersions
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public ProfileRouteVersions(AppDbContext db, TimeProvider? clock = null)
    {
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    public Task<DateTimeOffset> UpdateAsync(
        string key,
        string revision,
        CancellationToken ct) => UpdateAsync(key, revision, 1, ct);

    public Task<DateTimeOffset> UpdateAsync(
        string key,
        string revision,
        int minimumStepMilliseconds,
        CancellationToken ct) => _db.AloneAsync(async () =>
    {
        var current = await _db.ProfileRouteVersions.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == key, ct).ConfigureAwait(false);
        if (current?.Revision == revision)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(current.Updated);
        }

        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var previous = current?.Updated ?? 0;
        var next = checked(previous + minimumStepMilliseconds);
        var updated = Math.Max(now, next);
        var write = FormattableStringFactory.Create("""
            INSERT INTO ProfileRouteVersions (Id, Revision, Updated)
            VALUES ({0}, {1}, {2})
            ON CONFLICT(Id) DO UPDATE SET Revision = excluded.Revision, Updated = excluded.Updated
            """, key, revision, updated);
        await _db.Database.ExecuteSqlInterpolatedAsync(write, ct).ConfigureAwait(false);
        return DateTimeOffset.FromUnixTimeMilliseconds(updated);
    }, ct);
}
