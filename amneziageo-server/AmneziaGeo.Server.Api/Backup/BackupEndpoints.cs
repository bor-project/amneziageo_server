using AmneziaGeo.Server.Api.Auth;
using AmneziaGeo.Server.Api.Web;
using AmneziaGeo.Server.Auth;
using AmneziaGeo.Server.Dal;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;

namespace AmneziaGeo.Server.Api.Backup;

/// <summary>
/// What a backup the panel took in left: the panel starts over on it.
/// </summary>
/// <param name="Restarting">Whether the panel starts over on the backup.</param>
public sealed record BackupRestoreAnswer(bool Restarting);

/// <summary>
/// The routes a copy of the server database is taken through and put back through.
/// </summary>
public static class BackupEndpoints
{
    private const long Largest = PortableBackup.MaxBytes;
    private const string PortableType = "application/octet-stream";

    private sealed record BackupPassword(string? Password)
    {
        public override string ToString() => nameof(BackupPassword);
    }

    /// <summary>
    /// Maps the routes of the copy.
    /// </summary>
    public static IEndpointRouteBuilder MapBackup(this IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGroup("/api/backup").RequireScope(Scopes.ReadBackup).MapGet("/", TakeAsync);
        routes.MapGroup("/api/backup").RequireScope(Scopes.ReadBackup).RequireScope(Scopes.ManageAccess)
            .MapPost("/portable", DownloadPortableAsync);
        routes.MapGroup("/api/backup").RequireScope(Scopes.ManageAccess).MapPost("/restore", RestoreAsync);

        return routes;
    }

    /// <summary>
    /// Puts a backup the panel took in and left beside the database in its place before anything opens the database,
    /// the database it replaces set aside in the backup directory.
    /// </summary>
    public static WebApplicationBuilder RestoreDatabase(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var path = builder.Configuration["Database:Path"] is { Length: > 0 } set ? set : ServerDatabase.DefaultPath();
        var staged = DatabaseRestore.Staged(path);
        if (!File.Exists(staged))
        {
            return builder;
        }

        var rejected = $"{staged}.{Guid.NewGuid():N}.rejected";
        try
        {
            var newest = DatabaseCheck.Newest();
            var verdict = DatabaseCheck.JudgeRestore(staged, newest);
            if (!verdict.IsSound)
            {
                File.Move(staged, rejected);
                Console.Error.WriteLine($"Backup rejected before restart ({verdict.Code}). The previous database remains active.");
                return builder;
            }

            var now = DateTimeOffset.UtcNow;
            if (DatabaseRestore.Swap(path, now) is { } aside)
            {
                Console.WriteLine($"Database restored. The previous database is in {aside}.");
            }
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path) && File.Exists(staged))
        {
            Console.Error.WriteLine(ex);
            try
            {
                File.Move(staged, rejected);
            }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(move);
            }
            Console.Error.WriteLine("Backup installation failed. The previous database remains active.");
        }

        return builder;
    }

    private static Task<IResult> TakeAsync(
        HttpContext context,
        DatabaseBackup backup,
        IAuditLog audit,
        IDataProtectionProvider provider,
        CancellationToken ct) =>
        DownloadAsync(context, backup, audit, provider, null, ct);

    private static Task<IResult> DownloadPortableAsync(
        BackupPassword body,
        HttpContext context,
        DatabaseBackup backup,
        IAuditLog audit,
        IDataProtectionProvider provider,
        CancellationToken ct)
    {
        var password = body.Password ?? string.Empty;
        return DownloadAsync(context, backup, audit, provider, password, ct);
    }

    private static async Task<IResult> DownloadAsync(
        HttpContext context,
        DatabaseBackup backup,
        IAuditLog audit,
        IDataProtectionProvider provider,
        string? password,
        CancellationToken ct)
    {
        if (context.Caller() is not { } caller)
        {
            return Results.Unauthorized();
        }

        var now = DateTimeOffset.UtcNow;
        if (password is not null && !context.Request.IsHttps)
        {
            return NeedHttps();
        }

        if (password is not null && !PortableBackup.ValidPassword(password))
        {
            return Refuse(PortableBackup.PasswordRequired, "Use a backup password of 12 to 256 characters.");
        }

        var action = password is null ? "backup.take" : "backup.portable";
        var address = context.Address();
        await audit.WriteAsync(now, caller.Id, caller.Scheme, action, null, null, address, ct).ConfigureAwait(false);
        var file = await backup.CopyAsync(ct).ConfigureAwait(false);
        var sent = false;
        try
        {
            var name = FileName(context.Request.Host.Host, now);
            var type = "application/vnd.sqlite3";
            if (password is not null)
            {
                var result = PortableBackup.Export(file, password, provider, ct);
                if (!result.IsSound)
                {
                    return Refuse(result.Code, result.Message);
                }

                type = PortableType;
                name = Path.ChangeExtension(name, ".agbk");
            }

            context.Response.Headers.CacheControl = "no-store";
            var flags = FileOptions.DeleteOnClose | FileOptions.Asynchronous;
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, flags);
            sent = true;
            return Results.File(stream, type, name);
        }
        finally
        {
            if (!sent)
            {
                DatabaseRestore.Drop(file);
            }
        }
    }

    // Takes a backup in, checks that the panel comes up on it on this host, leaves it beside the database and starts
    // the panel over on it.
    private static async Task<IResult> RestoreAsync(
        HttpContext context,
        DatabaseBackup backup,
        WebOptions options,
        IDataProtectionProvider provider,
        IAuditLog audit,
        IHostApplicationLifetime life,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        if (context.Caller() is not { } caller)
        {
            return Results.Unauthorized();
        }

        var request = context.Request;
        var portable = request.HasFormContentType;
        if (portable && !request.IsHttps)
        {
            return NeedHttps();
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = portable ? Largest + 16384 : Largest;
        }

        var file = string.Empty;
        var password = string.Empty;
        try
        {
            if (portable)
            {
                var formOptions = new FormOptions { MultipartBodyLengthLimit = Largest, ValueLengthLimit = 1024, ValueCountLimit = 2 };
                var form = await request.ReadFormAsync(formOptions, ct).ConfigureAwait(false);
                password = form["password"].ToString();
                if (form.Files.Count != 1 || form.Files["file"] is not { } part)
                {
                    return Refuse("backup-empty", "Choose a portable backup file.");
                }

                using var input = part.OpenReadStream();
                file = await backup.ReceiveAsync(input, ct).ConfigureAwait(false);
            }
            else
            {
                file = await backup.ReceiveAsync(request.Body, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge } or InvalidDataException)
        {
            var logger = loggers.CreateLogger(typeof(BackupEndpoints));
            logger.LogWarning(ex, "Invalid backup upload");
            return Refuse("backup-large", "The panel accepts a backup of up to 1 GiB.", StatusCodes.Status413PayloadTooLarge);
        }

        var staged = false;
        try
        {
            var key = portable ? password : null;
            var rejected = Refusal(file, options, provider, key, ct);
            if (rejected is not null)
            {
                return rejected;
            }

            var now = DateTimeOffset.UtcNow;
            var address = context.Address();
            await audit.WriteAsync(now, caller.Id, caller.Scheme, "backup.restore", null, null, address, ct)
                .ConfigureAwait(false);
            backup.Stage(file);
            staged = true;
        }
        finally
        {
            if (!staged)
            {
                DatabaseRestore.Drop(file);
            }
        }

        loggers.CreateLogger(typeof(BackupEndpoints))
            .LogInformation("{Name} put a backup in place of the database, the panel starts over on it", caller.Name);
        PanelEndpoints.StartOver(life);

        var answer = new BackupRestoreAnswer(true);
        return Results.Accepted(value: answer);
    }

    private static IResult NeedHttps() => Refuse("backup-https", "Open the panel over HTTPS.");

    private static IResult? Refusal(
        string file,
        WebOptions options,
        IDataProtectionProvider provider,
        string? password,
        CancellationToken ct)
    {
        if (new FileInfo(file).Length == 0)
        {
            return Refuse("backup-empty", "the backup is empty");
        }

        var newest = DatabaseCheck.Newest();
        var verdict = password is null
            ? DatabaseCheck.JudgeRestore(file, newest, provider)
            : PortableBackup.Prepare(file, password, provider, ct);
        if (!verdict.IsSound)
        {
            return Refuse(verdict.Code, verdict.Message);
        }

        if (PanelStore.Held(file) is not { } held || Listening.Fault(options, held) is not { } fault)
        {
            return null;
        }

        var message = $"{fault}. Run amneziageo-server restore <file> in the server console.";
        return Refuse("backup-elsewhere", message);
    }

    // Answers a refusal with its code, 400 unless told otherwise.
    private static IResult Refuse(
        string code,
        string message,
        int status = StatusCodes.Status400BadRequest)
    {
        var failure = new Failure(code, message);
        return Results.Json(failure, statusCode: status);
    }

    // The name of the copy: the address of the panel and the time it was taken.
    private static string FileName(string host, DateTimeOffset now)
    {
        var name = new string(host.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-').ToArray());

        return name.Length > 0 ? $"amneziageo-{name}-{now:yyyyMMdd-HHmmss}.db" : $"amneziageo-{now:yyyyMMdd-HHmmss}.db";
    }
}
