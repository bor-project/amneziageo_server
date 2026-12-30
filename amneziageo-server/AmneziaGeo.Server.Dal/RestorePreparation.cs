using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Server.Dal;

/// <summary>
/// Проверяет и обновляет временную копию базы перед восстановлением.
/// </summary>
public static class RestorePreparation
{
    /// <summary>
    /// Обновляет копию, принятую панелью или консолью.
    /// </summary>
    public static async Task<DatabaseVerdict> PrepareAsync(
        string copy,
        IDataProtectionProvider provider,
        string? password,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var newest = DatabaseCheck.Newest();
        var check = password is null
            ? DatabaseCheck.JudgeRestore(copy, newest, provider)
            : PortableBackup.Prepare(copy, password, provider, ct);
        if (!check.IsSound)
        {
            return check;
        }

        try
        {
            await UpgradeAsync(copy, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return DatabaseCheck.JudgeRestore(copy, newest, provider);
        }
        catch (Exception ex) when (ex is InvalidDataException or SqliteException or InvalidOperationException
            or IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            return new DatabaseVerdict("backup-upgrade",
                "The backup could not be upgraded. The current database is unchanged. Check the server log or choose another backup.");
        }
    }

    /// <summary>
    /// Проверяет отложенное восстановление при запуске панели.
    /// </summary>
    public static async Task<DatabaseVerdict> PrepareStagedAsync(
        string database,
        CancellationToken ct)
    {
        var staged = DatabaseRestore.Staged(database);
        var copy = DatabaseBackup.Fresh(staged);
        try
        {
            using (var input = File.OpenRead(staged))
            {
                using var output = File.OpenWrite(copy);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }

            var provider = PortableBackup.Keys(database, readOnly: true);
            var verdict = await PrepareAsync(copy, provider, null, ct).ConfigureAwait(false);
            if (verdict.IsSound)
            {
                ct.ThrowIfCancellationRequested();
                DatabaseRestore.Stage(copy, database);
            }

            return verdict;
        }
        finally
        {
            DatabaseRestore.Drop(copy);
        }
    }

    private static async Task UpgradeAsync(
        string copy,
        CancellationToken ct)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = copy,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        var settings = options.ToString();
        using var connection = new SqliteConnection(settings);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await DatabaseSchema.UpgradeAsync(connection, ct).ConfigureAwait(false);
        command.CommandText = "PRAGMA journal_mode = DELETE";
        var journal = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (journal is not "delete")
        {
            throw new InvalidDataException("A restore requires a standalone database.");
        }
    }
}
