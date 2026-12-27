using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace AmneziaGeo.Server.Api.Xray;

internal sealed record XuiStored(string Url, string Token, string PanelId, bool RoutingEnabled = false, bool SharedNetwork = false);
internal sealed record XuiSettingsView(string? Url, bool HasToken, bool SharedNetwork = false);
internal sealed record XuiSettingsRequest(string? Url, string? Token, bool SharedNetwork = false);

internal sealed class XuiSettings
{
    private readonly string _file;
    private readonly IDataProtector _protector;
    private readonly ILogger<XuiSettings> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public XuiSettings(string directory, IDataProtectionProvider protection, ILogger<XuiSettings> logger)
    {
        _file = Path.Combine(directory, "3x-ui.json");
        _protector = protection.CreateProtector("AmneziaGeo.Xray.3XUI.Token.v1");
        _logger = logger;
    }

    internal bool HasSavedConnection => File.Exists(_file);

    public async Task<XuiStored?> ReadAsync(CancellationToken ct)
    {
        try
        {
            using var stream = File.OpenRead(_file);
            var stored = await JsonSerializer.DeserializeAsync<XuiStored>(stream, cancellationToken: ct).ConfigureAwait(false);
            if (stored is not { Url.Length: > 0, Token.Length: > 0, PanelId.Length: > 0 })
            {
                throw new XrayFailure("xray-settings");
            }

            return stored;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogError(ex, "Could not read the 3X-UI connection settings");
            throw new XrayFailure("xray-settings");
        }
    }

    public string ReadToken(XuiStored settings)
    {
        try
        {
            var protector = _protector.CreateProtector(settings.Url);
            return protector.Unprotect(settings.Token);
        }
        catch (CryptographicException ex)
        {
            _logger.LogError(ex, "Could not read the 3X-UI token");
            throw new XrayFailure("xray-token-unreadable");
        }
    }

    public Task SaveAsync(
        Uri address,
        string token,
        string panelId,
        CancellationToken ct,
        bool routingEnabled = false,
        bool sharedNetwork = false)
    {
        var url = address.AbsoluteUri;
        var protector = _protector.CreateProtector(url);
        var secured = protector.Protect(token);
        var next = new XuiStored(url, secured, panelId, routingEnabled, sharedNetwork);
        return WriteAsync(next, ct);
    }

    internal Task SetRoutingAsync(XuiStored current, bool enabled, CancellationToken ct)
    {
        return current.RoutingEnabled == enabled
            ? Task.CompletedTask
            : WriteAsync(current with { RoutingEnabled = enabled }, ct);
    }

    private async Task WriteAsync(XuiStored next, CancellationToken ct)
    {
        var temporary = _file + ".next";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        try
        {
            File.Delete(temporary);
            using (var stream = new FileStream(temporary, options))
            {
                await JsonSerializer.SerializeAsync(stream, next, cancellationToken: ct).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temporary, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not save the 3X-UI connection settings");
            throw new XrayFailure("xray-settings");
        }
    }

    public void Delete()
    {
        try
        {
            File.Delete(_file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not remove the 3X-UI connection settings");
            throw new XrayFailure("xray-settings");
        }
    }

    internal static Uri Address(string? input)
    {
        if (input is not { Length: > 0 and <= 2048 } || input.IndexOfAny(['\\', '?', '#']) >= 0
            || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var address)
            || address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 || address.Host.Length == 0)
        {
            throw new XrayFailure("xray-address");
        }

        var path = address.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/panel", StringComparison.Ordinal))
        {
            path = path[..^"/panel".Length];
        }

        var canonical = new UriBuilder(address) { Path = path + "/" };
        return canonical.Uri;
    }

    internal static string CheckToken(string? token)
    {
        if (token is not { Length: > 0 and <= 2048 } || token.Any(character => character <= ' ' || character >= '\x7f'))
        {
            throw new XrayFailure("xray-token-required");
        }

        return token;
    }
}
