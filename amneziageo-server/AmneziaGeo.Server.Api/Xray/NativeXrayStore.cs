using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed class NativeXrayStore
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IDataProtector _protection;
    private readonly ILogger<NativeXrayStore> _logger;
    private string? _revision;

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
        _logger = logger;
    }

    public async Task<NativeXrayState> LoadAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            var row = await db.XrayCore.AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
            _revision = row?.Configuration;
            if (_revision is null)
            {
                return new NativeXrayState();
            }
            var json = _protection.Unprotect(_revision);
            return JsonSerializer.Deserialize<NativeXrayState>(json) ?? throw new XrayFailure("xray-settings");
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or System.Data.Common.DbException)
        {
            _logger.LogError(ex, "Could not read the Xray configuration");
            throw new XrayFailure("xray-settings");
        }
    }

    public async Task SaveAsync(NativeXrayState state, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        try
        {
            var json = JsonSerializer.Serialize(state);
            var secured = _protection.Protect(json);
            var row = new XrayCoreEntity { Id = 1, Configuration = _revision ?? string.Empty };
            if (_revision is null)
            {
                db.XrayCore.Add(row);
            }
            else
            {
                db.XrayCore.Attach(row);
            }
            row.Configuration = secured;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            _revision = secured;
        }
        catch (Exception ex) when (ex is DbUpdateException or CryptographicException or System.Data.Common.DbException)
        {
            _logger.LogError(ex, "Could not save the Xray configuration");
            throw new XrayFailure("xray-settings");
        }
    }
}
