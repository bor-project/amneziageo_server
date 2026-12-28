using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// Copies the whole server database while the server keeps working, and takes in a backup to put in its place.
/// </summary>
public sealed class DatabaseBackup
{
    private readonly AppDbContext _db;

    /// <summary>
    /// ctor
    /// </summary>
    public DatabaseBackup(AppDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Writes a copy of the database into a new file next to it, open to its owner only, and returns the file's path.
    /// </summary>
    public async Task<string> CopyAsync(CancellationToken ct)
    {
        var connection = _db.Database.GetConnectionString() ?? string.Empty;
        var target = Fresh();
        try
        {
            using var from = new SqliteConnection(connection);
            from.Open();
            var options = new SqliteConnectionStringBuilder { DataSource = target, Pooling = false };
            var destination = options.ToString();
            using var to = new SqliteConnection(destination);
            await to.OpenAsync(ct).ConfigureAwait(false);
            from.BackupDatabase(to);
        }
        catch
        {
            File.Delete(target);
            throw;
        }

        return target;
    }

    /// <summary>
    /// Writes a backup the server is handed into a new file next to the database, open to its owner only, and returns
    /// the file's path.
    /// </summary>
    public async Task<string> ReceiveAsync(Stream source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);

        var target = Fresh();
        try
        {
            var file = new FileStream(target, FileMode.Truncate, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            await using (file.ConfigureAwait(false))
            {
                await source.CopyToAsync(file, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            File.Delete(target);
            throw;
        }

        return target;
    }

    /// <summary>
    /// Leaves a backup that passed its checks beside the database, where the server puts it in place once it starts
    /// over.
    /// </summary>
    public void Stage(string file)
    {
        ArgumentNullException.ThrowIfNull(file);

        var database = Source();
        DatabaseRestore.Stage(file, database);
    }

    // Returns the path of the database.
    private string Source()
    {
        var connection = _db.Database.GetConnectionString() ?? string.Empty;
        var settings = new SqliteConnectionStringBuilder(connection);
        return Path.GetFullPath(settings.DataSource);
    }

    // Makes an empty file next to the database, open to its owner only, and returns its path.
    private string Fresh()
    {
        var source = Source();
        return Fresh(source);
    }

    internal static string Fresh(string source)
    {
        var directory = Path.GetDirectoryName(source) ?? Path.GetTempPath();
        var name = $"backup-{Guid.NewGuid():N}.db";
        var target = Path.Combine(directory, name);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var file = new FileStream(target, options);

        return target;
    }
}
