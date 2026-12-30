using AmneziaGeo.Server.Dal;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Cli.Commands;

/// <summary>
/// The commands that look a backup of the database over.
/// </summary>
public static class BackupCommands
{
    /// <summary>
    /// Runs one backup command and returns the exit code.
    /// </summary>
    public static async Task<int> RunAsync(Arguments args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);

        var restore = args.Has("restore");
        var snapshot = args.Has("snapshot");
        var raw = args.Has("database");
        return args.At(1) switch
        {
            "check" when args.At(2) is { Length: > 0 } file => Check(file, restore),
            "prepare" when args.At(2) is { Length: > 0 } file =>
                await PrepareAsync(file, snapshot, raw, ct).ConfigureAwait(false),
            _ => Usage(),
        };
    }

    /// <summary>
    /// Prints ok for a sound database of the panel this release takes, or what is wrong with it.
    /// </summary>
    public static int Check(string file, bool restore = false)
    {
        var newest = DatabaseCheck.Newest();
        var database = ServerDatabase.DefaultPath();
        var provider = restore ? PortableBackup.Keys(database, readOnly: true) : null;
        var said = restore ? DatabaseCheck.JudgeRestore(file, newest, provider).Message : DatabaseCheck.Inspect(file, newest);
        Terminal.Say(said);

        return said == DatabaseCheck.Sound ? 0 : 1;
    }

    private static async Task<int> PrepareAsync(
        string file,
        bool snapshot,
        bool raw,
        CancellationToken ct)
    {
        var database = ServerDatabase.DefaultPath();
        var folder = Path.GetDirectoryName(database);
        var input = Path.GetDirectoryName(file);
        var name = Path.GetFileName(file);
        if (folder != input || !name.StartsWith(".amneziageo-restore.", StringComparison.Ordinal))
        {
            return Usage();
        }

        if (snapshot && !Consolidate(file))
        {
            return 1;
        }

        var password = snapshot || raw ? null : Terminal.AskSecret(string.Empty);
        var provider = PortableBackup.Keys(database, readOnly: password is null);
        var result = await RestorePreparation.PrepareAsync(file, provider, password, ct).ConfigureAwait(false);
        Terminal.Say(result.Message);
        return result.IsSound ? 0 : 1;
    }

    private static bool Consolidate(string file)
    {
        var settings = new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        };
        var connectionString = settings.ToString();
        try
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema = OFF";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA journal_mode = DELETE";
            var mode = command.ExecuteScalar() as string;
            if (mode != "delete")
            {
                Terminal.Fail("Could not consolidate the snapshot journal.");
                return false;
            }
        }
        catch (SqliteException ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            Terminal.Fail("Could not read the snapshot and its journal.");
            return false;
        }

        return true;
    }

    private static int Usage()
    {
        Terminal.Fail("usage: amneziageo-server backup check <file> [--restore]");

        return 2;
    }
}
