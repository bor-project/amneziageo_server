using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Dal;

public static class PortableBackup
{
    public const long MaxBytes = 1L << 30;
    public const string KeysUnavailable = "backup-keys-unavailable";
    public const string PasswordRequired = "backup-password-required";
    public const string CannotOpen = "backup-cannot-open";
    public const string ApplicationName = "AmneziaGeo.Federation";

    public static bool ValidPassword(string password) =>
        password.Length is >= 12 and <= 256 && !string.IsNullOrWhiteSpace(password)
        && !password.Any(char.IsControl);

    public static IDataProtectionProvider Keys(string database, bool readOnly)
    {
        var path = Path.GetFullPath(database);
        var directory = Path.GetDirectoryName(path)!;
        var folder = Path.Combine(directory, "federation-keys");
        if (!readOnly && !OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var location = new DirectoryInfo(folder);
        return DataProtectionProvider.Create(location, options =>
        {
            options.SetApplicationName(ApplicationName);
            if (readOnly)
            {
                options.DisableAutomaticKeyGeneration();
            }
        });
    }

    public static DatabaseVerdict Export(
        string copy,
        string password,
        IDataProtectionProvider provider,
        CancellationToken ct)
    {
        if (!ValidPassword(password))
        {
            return PasswordFault();
        }

        var file = DatabaseBackup.Fresh(copy);
        try
        {
            using (var snapshot = File.OpenRead(copy))
            using (var output = File.OpenWrite(file))
            using (var archive = BackupArchive.Write(output, snapshot, password, ct))
            {
                using var connection = Open(copy, false);
                BackupFields.Visit(connection, provider, archive.WriteSecret, ct);
                if (output.Length > MaxBytes)
                {
                    return new DatabaseVerdict("backup-large", "The portable backup would exceed 1 GiB.");
                }
            }

            ct.ThrowIfCancellationRequested();
            File.Move(file, copy, true);
            return new DatabaseVerdict(string.Empty, DatabaseCheck.Sound);
        }
        catch (Exception ex) when (InvalidSettings(ex))
        {
            return KeyFault();
        }
        finally
        {
            DatabaseRestore.Drop(file);
        }
    }

    public static DatabaseVerdict Prepare(
        string upload,
        string password,
        IDataProtectionProvider provider,
        CancellationToken ct)
    {
        if (!ValidPassword(password))
        {
            return PasswordFault();
        }

        var newest = DatabaseCheck.Newest();
        var copy = DatabaseBackup.Fresh(upload);
        try
        {
            using (var input = File.OpenRead(upload))
            {
                using var archive = Unpack(input, copy, password, ct);
                var verdict = DatabaseCheck.Judge(copy, newest);
                if (!verdict.IsSound)
                {
                    return verdict;
                }

                using var connection = Open(copy, true);
                using var transaction = connection.BeginTransaction();
                BackupFields.Visit(connection, provider, archive.ReadSecret, ct, transaction);
                if (input.Position != input.Length)
                {
                    return ReadFault();
                }

                ct.ThrowIfCancellationRequested();
                transaction.Commit();
            }

            var check = DatabaseCheck.JudgeRestore(copy, newest, provider);
            if (check.IsSound)
            {
                ct.ThrowIfCancellationRequested();
                File.Move(copy, upload, true);
            }

            return check;
        }
        catch (Exception ex) when (InvalidSettings(ex))
        {
            return ReadFault();
        }
        finally
        {
            DatabaseRestore.Drop(copy);
        }
    }

    internal static DatabaseVerdict? Check(
        SqliteConnection connection,
        IDataProtectionProvider provider)
    {
        try
        {
            BackupFields.Visit(connection, provider, Verify, CancellationToken.None);
            return null;
        }
        catch (Exception ex) when (InvalidSettings(ex))
        {
            return KeyFault();
        }
    }

    private static string Verify(IDataProtector protector, string stored)
    {
        var bytes = Base64Url.DecodeFromChars(stored);
        var clear = protector.Unprotect(bytes);
        CryptographicOperations.ZeroMemory(clear);
        return stored;
    }

    private static BackupArchive Unpack(
        Stream input,
        string copy,
        string password,
        CancellationToken ct)
    {
        using var output = File.OpenWrite(copy);
        return BackupArchive.Read(input, output, password, ct);
    }

    private static SqliteConnection Open(string path, bool write)
    {
        var full = Path.GetFullPath(path);
        var source = write ? path : new Uri(full).AbsoluteUri + "?immutable=1";
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = source,
            Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        var settings = options.ToString();
        var connection = new SqliteConnection(settings);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema = OFF";
            command.ExecuteNonQuery();
            if (write)
            {
                command.CommandText = "PRAGMA journal_mode = DELETE";
                if (command.ExecuteScalar() is not "delete")
                {
                    throw new InvalidDataException("A restore requires a standalone database.");
                }
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static bool InvalidSettings(Exception ex) =>
        ex is CryptographicException or JsonException or SqliteException or FormatException or InvalidOperationException
            or InvalidDataException or EndOfStreamException or InvalidCastException or ArgumentException or IndexOutOfRangeException;

    private static DatabaseVerdict PasswordFault() =>
        new(PasswordRequired, "Use a backup password of 12 to 256 characters.");

    private static DatabaseVerdict KeyFault() =>
        new(KeysUnavailable, "This server cannot read protected settings. Create a portable backup on the original server or restore its original keys.");

    private static DatabaseVerdict ReadFault() =>
        new(CannotOpen, "Could not open the portable backup. Check its password and try the original file.");
}
