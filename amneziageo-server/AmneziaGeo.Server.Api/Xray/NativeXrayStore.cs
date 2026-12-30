using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Api.Traffic;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class NativeXrayStore
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IDataProtector _protection;
    private readonly ILogger<NativeXrayStore> _logger;
    private readonly XraySettingsRecords _records;
    private long? _revision;

    /// <summary>
    /// ctor
    /// </summary>
    public NativeXrayStore(
        IServiceScopeFactory scopes,
        IDataProtectionProvider protection,
        ILogger<NativeXrayStore> logger)
    {
        _scopes = scopes;
        _protection = protection.CreateProtector("AmneziaGeo.Xray.Core.v1");
        _records = new XraySettingsRecords(protection);
        _logger = logger;
    }

    internal Task PrepareAdmissionsAsync(
        XrayAdmissionMap admissions,
        NativeXrayState before,
        NativeXrayState after,
        CancellationToken ct) => admissions.PrepareAsync(before, after, _scopes, ct);

    internal async Task<XrayAdmissionMap> ReadAdmissionsAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        return await XrayAdmissionMap.ReadAsync(scope.ServiceProvider, ct).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyDictionary<Guid, ProfileRate>> ReadLimitsAsync(
        DateTimeOffset now,
        CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            var snapshot = await TrafficLimitSnapshot.ReadAsync(db, now, ct).ConfigureAwait(false);
            return snapshot.Xray;
        }
        catch (Exception ex) when (StorageFailure(ex) || ex is FormatException or InvalidDataException)
        {
            _logger.LogError(ex, "Could not read the Xray traffic limits");
            throw new XrayFailure("xray-settings");
        }
    }

    public async Task<NativeXrayState> LoadAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var core = await db.XrayCore.SingleOrDefaultAsync(ct).ConfigureAwait(false);
                var state = core is null || core.Revision == 0
                    ? await InitializeAsync(db, core, ct).ConfigureAwait(false)
                    : await _records.ReadAsync(db, core, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                _revision = core?.Revision ?? 1;
                return state;
            }
        }
        catch (Exception ex) when (StorageFailure(ex))
        {
            _logger.LogError(ex, "Could not read the Xray configuration");
            throw new XrayFailure("xray-settings");
        }
    }

    private async Task<NativeXrayState> InitializeAsync(
        AppDbContext db,
        XrayCoreEntity? existing,
        CancellationToken ct)
    {
        var core = existing ?? new XrayCoreEntity { Id = 1 };
        if (existing is null)
        {
            db.XrayCore.Add(core);
        }
        var state = existing is null ? new NativeXrayState() : ReadPrevious(core.Configuration);
        await _records.StageAsync(db, core, state, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return state;
    }

    private NativeXrayState ReadPrevious(string value)
    {
        var json = _protection.Unprotect(value);
        return JsonSerializer.Deserialize<NativeXrayState>(json) ?? throw new XrayFailure("xray-settings");
    }

    public Task SaveAsync(
        NativeXrayState state,
        CancellationToken ct,
        Action<AppDbContext>? stage = null) =>
        PersistAsync(state, stage, false, ct);

    public Task SaveUsageAsync(NativeXrayState state, CancellationToken ct) =>
        PersistAsync(state, null, true, ct);

    private async Task PersistAsync(
        NativeXrayState state,
        Action<AppDbContext>? stage,
        bool usageOnly,
        CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            var row = await db.XrayCore.SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (row?.Revision != _revision || row is null && usageOnly)
            {
                throw new XrayFailure("xray-revision");
            }
            if (row is null)
            {
                row = new XrayCoreEntity { Id = 1 };
                db.XrayCore.Add(row);
            }
            if (usageOnly)
            {
                await StageUsageAsync(db, row, state, ct).ConfigureAwait(false);
            }
            else
            {
                stage?.Invoke(db);
                await _records.StageAsync(db, row, state, ct).ConfigureAwait(false);
            }
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            _revision = row.Revision;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogWarning(ex, "The stored Xray revision changed");
            throw new XrayFailure("xray-revision");
        }
        catch (DbUpdateException ex) when (_revision is null &&
            ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 1555 })
        {
            _logger.LogWarning(ex, "Could not create the initial Xray revision");
            throw new XrayFailure("xray-revision");
        }
        catch (Exception ex) when (StorageFailure(ex))
        {
            _logger.LogError(ex, "Could not save the Xray configuration");
            throw new XrayFailure("xray-settings");
        }
    }

    private static async Task StageUsageAsync(
        AppDbContext db,
        XrayCoreEntity core,
        NativeXrayState state,
        CancellationToken ct)
    {
        var rows = await db.XrayClientPolicies.Join(db.XrayClients, p => p.ClientId, c => c.Id,
            (policy, client) => new { Policy = policy, client.PanelId, client.ProviderEmail })
            .Where(item => item.PanelId == state.PanelId)
            .ToDictionaryAsync(item => item.ProviderEmail, item => item.Policy, ct).ConfigureAwait(false);
        foreach (var client in state.Clients)
        {
            if (!rows.TryGetValue(client.Email, out var policy))
            {
                throw new XrayFailure("xray-revision");
            }
            policy.Upload = client.Upload;
            policy.Download = client.Download;
            policy.BlockedUntil = client.BlockedUntil;
            policy.ExpiryTime = client.Policy.ExpiryTime;
        }
        var totals = state.Clients.Where(client => client.Bindings is not null)
            .SelectMany(client => client.Bindings!.Values).ToDictionary(binding => binding.Id);
        if (totals.Count > 0)
        {
            var links = await db.XrayConfigurations.Where(link => link.Ready && link.Client.PanelId == state.PanelId
                    && (link.Client.PersonalDeviceId.HasValue || link.Client.DelegatedDeviceId.HasValue))
                .ToListAsync(ct).ConfigureAwait(false);
            if (links.Count != totals.Count)
            {
                throw new XrayFailure("xray-revision");
            }

            foreach (var link in links)
            {
                if (!totals.TryGetValue(link.Id, out var total))
                {
                    throw new XrayFailure("xray-revision");
                }
                link.Upload = total.Upload;
                link.Download = total.Download;
            }
        }
        core.Revision = checked(core.Revision + 1);
    }

    private static bool StorageFailure(Exception error) => error is DbUpdateException or CryptographicException
        or JsonException or System.Data.Common.DbException or InvalidOperationException or ArgumentException or OverflowException;
}
