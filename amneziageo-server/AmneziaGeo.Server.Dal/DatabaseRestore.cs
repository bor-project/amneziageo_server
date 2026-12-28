using System.Globalization;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// Leaves a backup the server was handed beside the database and puts it in place of the database as the server
/// starts over, keeping the database it replaces aside.
/// </summary>
public static class DatabaseRestore
{
    /// <summary>
    /// The name of the file beside the database a backup waits in until the server starts over.
    /// </summary>
    public const string Name = "restore.db";

    private static readonly string[] Journals = ["-wal", "-shm", "-journal"];

    /// <summary>
    /// Returns where a backup waits beside the database until the server starts over.
    /// </summary>
    public static string Staged(string database)
    {
        ArgumentNullException.ThrowIfNull(database);

        var folder = Folder(database);
        return Path.Combine(folder, Name);
    }

    /// <summary>
    /// Leaves a backup beside the database for the next start, in place of one that waited there before.
    /// </summary>
    public static void Stage(string backup, string database)
    {
        ArgumentNullException.ThrowIfNull(backup);
        ArgumentNullException.ThrowIfNull(database);

        var staged = Staged(database);
        Clear(backup);
        Clear(staged);
        File.Move(backup, staged, overwrite: true);
    }

    /// <summary>
    /// Takes a backup that was turned down off the disk, along with what reading it left beside it.
    /// </summary>
    public static void Drop(string backup)
    {
        ArgumentNullException.ThrowIfNull(backup);

        File.Delete(backup);
        Clear(backup);
    }

    /// <summary>
    /// Puts the backup that waits beside the database in its place, open to its owner only, after moving the database
    /// and its journal into a folder of the backup directory named by the time; returns that folder, or null when no
    /// backup waits.
    /// </summary>
    public static string? Swap(string database, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(database);

        var staged = Staged(database);
        if (!File.Exists(staged))
        {
            return null;
        }

        var target = Path.GetFullPath(database);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var folder = Folder(target);
        var stamp = now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = stamp + "-before-restore";
        var aside = Path.Combine(folder, "backup", name);
        if (Directory.Exists(aside))
        {
            var unique = $"{name}-{Guid.NewGuid():N}";
            aside = Path.Combine(folder, "backup", unique);
        }

        Directory.CreateDirectory(aside);
        if (File.Exists(target))
        {
            var title = Path.GetFileName(target);
            var saved = Path.Combine(aside, title);
            File.Copy(target, saved);
        }

        var moved = new Stack<(string Original, string Saved)>();
        try
        {
            foreach (var tail in Journals)
            {
                var original = target + tail;
                if (Directory.Exists(original))
                {
                    throw new IOException("A journal path is occupied by a directory.");
                }

                if (!File.Exists(original))
                {
                    continue;
                }

                var title = Path.GetFileName(original);
                var saved = Path.Combine(aside, title);
                File.Move(original, saved);
                moved.Push((original, saved));
            }

            File.Move(staged, target, overwrite: true);
        }
        catch (Exception swap)
        {
            try
            {
                foreach (var pair in moved)
                {
                    File.Move(pair.Saved, pair.Original);
                }
            }
            catch (Exception rollback)
            {
                throw new AggregateException("The previous database journals could not be restored.", swap, rollback);
            }

            throw;
        }

        return aside;
    }

    // Returns the directory the database lies in.
    private static string Folder(string database)
    {
        var path = Path.GetFullPath(database);
        return Path.GetDirectoryName(path) ?? ".";
    }

    // Takes the journal a reader of a database file left beside it off the disk.
    private static void Clear(string file)
    {
        foreach (var tail in Journals)
        {
            File.Delete(file + tail);
        }
    }
}
